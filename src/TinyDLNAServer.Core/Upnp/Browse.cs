using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using System.Xml;
using Microsoft.AspNetCore.Http;

namespace TinyDLNAServer;

internal static class Browse
{
    private const string Didl = "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/";
    private const string Dc = "http://purl.org/dc/elements/1.1/";
    private const string Upnp = "urn:schemas-upnp-org:metadata-1-0/upnp/";
    private static readonly byte[] Prefix = Encoding.UTF8.GetBytes(Soap.Start +
        $"<u:BrowseResponse xmlns:u=\"{Descriptions.DirectoryService}\"><Result>");
    private static readonly XmlWriterSettings XmlSettings = new()
    {
        Encoding = new UTF8Encoding(false),
        OmitXmlDeclaration = true,
        NewLineHandling = NewLineHandling.None
    };

    internal static async Task WriteAsync(HttpResponse response, MediaCatalogSnapshot snapshot,
        Dictionary<string, string> args, string origin, CancellationToken token)
    {
        if (args.Count != 6 || !args.TryGetValue("ObjectID", out var id) || id.Length == 0 ||
            !args.TryGetValue("BrowseFlag", out var flag) || flag is not ("BrowseMetadata" or "BrowseDirectChildren") ||
            !args.TryGetValue("Filter", out var filter) || !args.TryGetValue("SortCriteria", out var sort) ||
            !uint.TryParse(args.GetValueOrDefault("StartingIndex"), NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ||
            !uint.TryParse(args.GetValueOrDefault("RequestedCount"), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            throw new Fault(402);
        if (sort.Length != 0) throw new Fault(709);
        Entry entry = (Entry?)snapshot.Containers.GetValueOrDefault(id) ?? snapshot.Videos.GetValueOrDefault(id)
            ?? throw new Fault(701);
        bool metadata = flag == "BrowseMetadata";
        Entry[] items = metadata ? [entry] : (entry as Container)?.Children ?? throw new Fault(710);
        int first = metadata ? 0 : (int)Math.Min(offset, (uint)items.Length);
        int returned = (int)Math.Min((uint)(items.Length - first), metadata || count == 0 ? uint.MaxValue : count);
        var fields = filter.Split(',', StringSplitOptions.TrimEntries);
        bool all = fields.Contains("*");
        bool size = all || fields.Contains("res@size");
        bool date = all || fields.Contains("dc:date");
        bool resource = all || fields.Any(f => f == "res" || f.StartsWith("res@", StringComparison.Ordinal));
        var suffix = Encoding.UTF8.GetBytes($"</Result><NumberReturned>{returned}</NumberReturned>" +
            $"<TotalMatches>{items.Length}</TotalMatches><UpdateID>{snapshot.SystemUpdateId}</UpdateID>" +
            "</u:BrowseResponse>" + Soap.End);

        if (returned <= 64)
        {
            using var small = new EscapedXmlBuffer(16384, grow: true);
            await Render(small, null);
            response.ContentLength = small.Total;
            await response.StartAsync(token);
            await small.DrainAsync(response.BodyWriter, token);
            return;
        }

        using (var counter = new EscapedXmlBuffer(4096, counting: true))
        {
            await Render(counter, null);
            response.ContentLength = counter.Total;
        }
        await response.StartAsync(token);
        using var output = new EscapedXmlBuffer(16384);
        await Render(output, response.BodyWriter);

        async Task Render(EscapedXmlBuffer buffer, PipeWriter? writer)
        {
            buffer.Raw(Prefix);
            using var xml = XmlWriter.Create(buffer, XmlSettings);
            xml.WriteStartElement("DIDL-Lite", Didl);
            xml.WriteAttributeString("xmlns", "dc", null, Dc);
            xml.WriteAttributeString("xmlns", "upnp", null, Upnp);
            for (var i = first; i < first + returned; i++)
            {
                token.ThrowIfCancellationRequested();
                var current = items[i];
                xml.WriteStartElement(current is Video ? "item" : "container", Didl);
                xml.WriteAttributeString("id", current.Id);
                xml.WriteAttributeString("parentID", current.Parent);
                xml.WriteAttributeString("restricted", "1");
                if (current is Container folder)
                    xml.WriteAttributeString("childCount", XmlConvert.ToString(folder.Children.Length));
                xml.WriteElementString("dc", "title", Dc, SafeText(current.Title));
                xml.WriteElementString("upnp", "class", Upnp, current is Video
                    ? "object.item.videoItem" : "object.container.storageFolder");
                if (current is Video video)
                {
                    if (date) xml.WriteElementString("dc", "date", Dc,
                        video.Modified.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    if (resource)
                    {
                        xml.WriteStartElement("res", Didl);
                        if (size) xml.WriteAttributeString("size", XmlConvert.ToString(video.Size));
                        xml.WriteAttributeString("protocolInfo", $"http-get:*:{video.Format.Mime()}:{VideoTypes.Features}");
                        xml.WriteString($"{origin}/media/{video.Id}.{video.Format.Extension()}");
                        xml.WriteEndElement();
                    }
                }
                xml.WriteEndElement();
                // Keep synchronous XmlWriter operations in memory. Only async drains touch Kestrel.
                if (writer != null)
                {
                    xml.Flush();
                    if (buffer.Buffered >= 8192) await buffer.DrainAsync(writer, token);
                }
            }
            xml.WriteEndElement();
            xml.Flush();
            buffer.Raw(suffix);
            if (writer != null) await buffer.DrainAsync(writer, token);
        }
    }

    private static string SafeText(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (XmlConvert.IsXmlChar(value[i])) continue;
            if (char.IsSurrogatePair(value, i)) { i++; continue; }
            return string.Concat(value.EnumerateRunes().Where(r => !r.IsBmp || XmlConvert.IsXmlChar((char)r.Value)));
        }
        return value;
    }
}

// XmlWriter produces UTF-8 DIDL. The SOAP Result carries that XML as escaped text.
// A full pass over exactly the same slice and escaping rules gives the wire length.
internal sealed class EscapedXmlBuffer(int capacity, bool counting = false, bool grow = false) : Stream
{
    private byte[] _bytes = ArrayPool<byte>.Shared.Rent(capacity);
    internal int Buffered { get; private set; }
    internal long Total { get; private set; }

    internal void Raw(ReadOnlySpan<byte> value)
    {
        Total += value.Length;
        if (counting)
        {
            if (Buffered + value.Length > _bytes.Length) Buffered = 0;
            if (value.Length > _bytes.Length) return;
        }
        if (Buffered + value.Length > _bytes.Length)
        {
            if (!grow) throw new IOException("DIDL entry exceeds the output buffer");
            var bigger = ArrayPool<byte>.Shared.Rent(Math.Max(_bytes.Length * 2, Buffered + value.Length));
            _bytes.AsSpan(0, Buffered).CopyTo(bigger);
            ArrayPool<byte>.Shared.Return(_bytes);
            _bytes = bigger;
        }
        value.CopyTo(_bytes.AsSpan(Buffered));
        Buffered += value.Length;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            int i = buffer.IndexOfAny((byte)'&', (byte)'<', (byte)'>');
            if (i < 0) { Raw(buffer); return; }
            Raw(buffer[..i]);
            Raw(buffer[i] == '&' ? "&amp;"u8 : buffer[i] == '<' ? "&lt;"u8 : "&gt;"u8);
            buffer = buffer[(i + 1)..];
        }
    }

    internal async ValueTask DrainAsync(PipeWriter writer, CancellationToken token)
    {
        var result = await writer.WriteAsync(_bytes.AsMemory(0, Buffered), token);
        Buffered = 0;
        if (result.IsCanceled || result.IsCompleted) throw new OperationCanceledException(token);
    }

    protected override void Dispose(bool disposing)
    {
        if (_bytes.Length != 0) ArrayPool<byte>.Shared.Return(_bytes);
        _bytes = [];
        base.Dispose(disposing);
    }

    public override bool CanWrite => true;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override long Length => Total;
    public override long Position { get => Total; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
