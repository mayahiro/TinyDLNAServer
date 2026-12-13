using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TinyDLNAServer;

internal static class Ipv4
{
    private static bool Parse(string? text, out IPAddress address)
    {
        address = IPAddress.None;
        if (!IPAddress.TryParse(text, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.ToString() != text) return false;
        address = ip;
        return true;
    }

    internal static bool IsCidr(string? text)
    {
        if (text is null || !IPNetwork.TryParse(text, out var cidr) || cidr.PrefixLength < 1) return false;
        return Parse(text.Split('/')[0], out _) && cidr.ToString() == text;
    }

    internal static bool IsBinding(string? text) => Parse(text, out var ip) && Usable(ip);

    internal static bool Usable(IPAddress ip)
    {
        Span<byte> bytes = stackalloc byte[4];
        return ip.TryWriteBytes(bytes, out _) && bytes[0] is > 0 and < 224
            && !(bytes[0] == 169 && bytes[1] == 254);
    }

    internal static IPNetwork Subnet(IPAddress address, int bits)
    {
        Span<byte> bytes = stackalloc byte[4];
        address.TryWriteBytes(bytes, out _);
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] &= (byte)(255 << Math.Clamp((i + 1) * 8 - bits, 0, 8));
        return new IPNetwork(new IPAddress(bytes), bits);
    }
}

internal enum Profile { Unknown, Public, Private, DomainAuthenticated }

internal interface INetworkProfileProvider
{
    IReadOnlyDictionary<Guid, Profile> Read();
}

internal interface INetworkChangeMonitor : IDisposable
{
    void Subscribe(Action changed);
}

internal sealed record Adapter(string Name, int Index, IPAddress Address, int Prefix, Profile Profile,
    bool Up, bool Multicast, bool Gateway, NetworkInterfaceType Type);

internal sealed record Binding(IPAddress Address, int Index, IPNetwork Subnet, bool SupportsMulticast)
{
    internal bool CanMulticast => SupportsMulticast && !IPAddress.IsLoopback(Address);

    internal bool Allows(IPAddress? source, IPNetwork[] extra)
    {
        if (source is null) return false;
        if (source.IsIPv4MappedToIPv6) source = source.MapToIPv4();
        if (!Ipv4.Usable(source) || IPAddress.IsLoopback(source) != IPAddress.IsLoopback(Address)) return false;
        if (Subnet.Contains(source)) return true;
        foreach (var cidr in extra)
            if (cidr.Contains(source)) return true;
        return false;
    }
}

internal sealed class NetworkSelection(INetworkProfileProvider profiles, ServerLog log)
{
    internal Binding[] Select(NetworkSettings settings)
    {
        var result = new List<Binding>();
        try
        {
            var categories = settings.Mode == "explicit" ? null : profiles.Read();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var profile = categories?.GetValueOrDefault(Guid.TryParse(nic.Id, out var id) ? id : Guid.Empty)
                    ?? Profile.Unknown;
                var category = categories == null ? "判定対象外" : profile.ToString();
                try
                {
                    var info = nic.GetIPProperties();
                    var index = info.GetIPv4Properties()?.Index ?? 0;
                    var gateway = info.GatewayAddresses.Any(g => Ipv4.Usable(g.Address));
                    bool hasIp = false;
                    foreach (var a in info.UnicastAddresses)
                    {
                        if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        hasIp = true;
                        var adapter = new Adapter(nic.Name, index, a.Address, a.PrefixLength, profile,
                            nic.OperationalStatus == OperationalStatus.Up, nic.SupportsMulticast, gateway,
                            nic.NetworkInterfaceType);
                        var reason = Exclusion(adapter, settings);
                        log.Write($"NIC {nic.Name} {category} {a.Address}/{a.PrefixLength} {reason ?? "採用"}");
                        if (reason == null)
                            result.Add(new Binding(a.Address, index, Ipv4.Subnet(a.Address, a.PrefixLength),
                                adapter.Multicast && adapter.Type != NetworkInterfaceType.Loopback));
                    }
                    if (!hasIp) log.Write($"NIC {nic.Name} {category} IPv4 なし");
                }
                catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
                {
                    log.Write($"NIC {nic.Name} 情報取得失敗 {ex.Message}", Level.Warning);
                }
            }
        }
        catch (Exception ex)
        {
            log.Write($"ネットワークの判定に失敗しました {ex.Message}", Level.Error);
            return [];
        }

        // Never pick a policy arbitrarily if two interfaces own the same address.
        return result.GroupBy(b => b.Address).Where(g => g.Count() == 1)
            .Select(g => g.Single()).OrderBy(b => b.Address.ToString(), StringComparer.Ordinal).ToArray();
    }

    internal static string? Exclusion(Adapter a, NetworkSettings settings)
    {
        if (!a.Up || a.Index <= 0 || a.Prefix is < 1 or > 32 || !Ipv4.Usable(a.Address)) return "IPv4 無効";
        if (settings.Mode == "explicit")
            return settings.BindAddresses.Contains(a.Address.ToString()) ||
                settings.Interfaces.Contains(a.Name, StringComparer.OrdinalIgnoreCase) ? null : "指定外";
        if (a.Type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel || IPAddress.IsLoopback(a.Address))
            return "ループバックまたはトンネル";
        if (!a.Multicast || !a.Gateway) return "マルチキャストまたはゲートウェイなし";
        if (a.Profile != Profile.Private) return "プライベート以外";
        return settings.ExcludeInterfaces.Contains(a.Name, StringComparer.OrdinalIgnoreCase) ? "除外指定" : null;
    }
}
