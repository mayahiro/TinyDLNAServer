using System.Buffers.Text;
using System.Net;
using System.Text;

namespace TinyDLNAServer;

internal readonly record struct Search(int Target, int DelayMs)
{
    internal const int All = -1;

    internal static Search? Parse(ReadOnlySpan<byte> data, bool multicast, byte[][] targets)
    {
        if (data.Length > 4096 || !data.EndsWith("\r\n\r\n"u8)) return null;
        int first = data.IndexOf("\r\n"u8);
        if (first < 0 || !Equal(data[..first], "M-SEARCH * HTTP/1.1"u8)) return null;
        data = data[(first + 2)..];
        bool man = false;
        int? target = null;
        int? mx = null;
        while (data.Length > 2)
        {
            int end = data.IndexOf("\r\n"u8);
            if (end <= 0) return null;
            var line = data[..end];
            int colon = line.IndexOf((byte)':');
            if (colon < 1) return null;
            var key = line[..colon];
            var value = Trim(line[(colon + 1)..]);
            if (Equal(key, "MAN"u8))
            {
                if (man || !Equal(value, "\"ssdp:discover\""u8)) return null;
                man = true;
            }
            else if (Equal(key, "ST"u8))
            {
                if (target.HasValue) return null;
                if (Equal(value, "ssdp:all"u8)) target = All;
                else
                {
                    for (int i = 0; i < targets.Length; i++)
                        if (Equal(value, targets[i])) { target = i; break; }
                    if (!target.HasValue) return null;
                }
            }
            else if (Equal(key, "MX"u8))
            {
                if (mx.HasValue || !Utf8Parser.TryParse(value, out uint n, out int read) || read != value.Length)
                    return null;
                mx = (int)Math.Min(n, 3);
            }
            data = data[(end + 2)..];
        }
        if (!man || !target.HasValue || (multicast && !mx.HasValue)) return null;
        return new Search(target.Value, multicast ? Random.Shared.Next(mx.GetValueOrDefault() * 1000 + 1) : 0);
    }

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> value)
    {
        while (!value.IsEmpty && value[0] is 32 or 9) value = value[1..];
        while (!value.IsEmpty && value[^1] is 32 or 9) value = value[..^1];
        return value;
    }

    private static bool Equal(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        System.Text.Ascii.EqualsIgnoreCase(a, b);
}

internal sealed class Advertisements
{
    private const string Server = "SERVER: Windows/10.0 UPnP/1.1 TinyDLNAServer/1.0\r\n";
    private const string Host = "HOST: 239.255.255.250:1900\r\n";
    private readonly string[] _responses;
    internal byte[][] Targets { get; }
    internal byte[][] Alive { get; }
    internal byte[][] Bye { get; }

    internal Advertisements(Settings settings, IPAddress address, int boot, int config)
    {
        string uuid = $"uuid:{settings.ServerUuid}";
        string[] targets = ["upnp:rootdevice", uuid, Descriptions.DeviceType,
            Descriptions.DirectoryService, Descriptions.ConnectionService];
        Targets = targets.Select(Encoding.ASCII.GetBytes).ToArray();
        var ids = $"BOOTID.UPNP.ORG: {boot}\r\nCONFIGID.UPNP.ORG: {config}\r\n";
        var info = $"CACHE-CONTROL: max-age=1800\r\nLOCATION: http://{address}:{settings.Network.Port}/device.xml\r\n" + Server;
        string Usn(string t) => "USN: " + (t == uuid ? t : $"{uuid}::{t}") + "\r\n";
        byte[] Notify(string t, bool alive) => Encoding.ASCII.GetBytes("NOTIFY * HTTP/1.1\r\n" + Host +
            (alive ? info : "") + $"NT: {t}\r\nNTS: ssdp:{(alive ? "alive" : "byebye")}\r\n" + Usn(t) + ids + "\r\n");
        Alive = targets.Select(t => Notify(t, true)).ToArray();
        Bye = targets.Select(t => Notify(t, false)).ToArray();
        _responses = targets.Select(t => "EXT:\r\n" + info + $"ST: {t}\r\n" + Usn(t) + ids + "\r\n").ToArray();
    }

    internal byte[] Response(int i) => Encoding.ASCII.GetBytes(
        $"HTTP/1.1 200 OK\r\nDATE: {DateTime.UtcNow:R}\r\n" + _responses[i]);
}
