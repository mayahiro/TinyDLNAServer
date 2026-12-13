using System.Net;
using System.Net.Sockets;

namespace TinyDLNAServer;

internal sealed class PendingSearches
{
    private readonly SemaphoreSlim _slots = new(64, 64);

    internal bool Schedule(Search query, CancellationToken network, CancellationToken generation, Func<int, CancellationToken, Task> send)
    {
        if (!_slots.Wait(0)) return false;
        _ = RespondAsync(query, network, generation, send);
        return true;
    }

    private async Task RespondAsync(Search query, CancellationToken network, CancellationToken generation,
        Func<int, CancellationToken, Task> send)
    {
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(network, generation);
            if (query.DelayMs > 0) await Task.Delay(query.DelayMs, stop.Token);
            for (int i = 0; i < 5; i++)
            {
                if (query.Target != Search.All && i != query.Target) continue;
                stop.Token.ThrowIfCancellationRequested();
                await send(i, stop.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        finally { _slots.Release(); }
    }
}

internal sealed class Discovery : IAsyncDisposable
{
    private static readonly IPEndPoint Group = new(IPAddress.Parse("239.255.255.250"), 1900);
    private readonly List<Channel> _channels = [];
    private readonly List<Socket> _receivers = [];
    private readonly List<Task> _loops = [];
    private readonly CancellationTokenSource _stop;
    private readonly PendingSearches _pending = new();
    private readonly HostContext _context;

    private sealed record Channel(Binding Nic, Socket Sender, Advertisements Packets);

    internal Discovery(HostContext context)
    {
        _context = context;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(context.Stop);
    }

    internal void Start()
    {
        foreach (var nic in _context.Bindings)
        {
            var address = nic.Address;
            var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var packets = new Advertisements(_context.Settings, address, _context.BootId, _context.ConfigId);
            var channel = new Channel(nic, sender, packets);
            _channels.Add(channel);
            sender.Bind(new IPEndPoint(address, 0));
            sender.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
            sender.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
            var receiver = OperatingSystem.IsWindows() ? Receiver(address) :
                _receivers.Count == 0 ? Receiver(IPAddress.Any) : _receivers[0];
            receiver.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                new MulticastOption(Group.Address, address));
        }
        foreach (var receiver in _receivers) _loops.Add(ReceiveAsync(receiver, _stop.Token));
        _loops.Add(AdvertiseAsync(_stop.Token));
    }

    private Socket Receiver(IPAddress local)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _receivers.Add(socket);
        socket.ExclusiveAddressUse = false;
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
        socket.Bind(new IPEndPoint(local, 1900));
        return socket;
    }

    private async Task ReceiveAsync(Socket socket, CancellationToken token)
    {
        var data = new byte[4096];
        var any = new IPEndPoint(IPAddress.Any, 0);
        var local = ((IPEndPoint)socket.LocalEndPoint!).Address;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var result = await socket.ReceiveMessageFromAsync(data.AsMemory(), SocketFlags.None, any, token);
                if ((result.SocketFlags & SocketFlags.Truncated) != 0) continue;
                var destination = result.PacketInformation.Address;
                var multicast = Group.Address.Equals(destination);
                var source = (IPEndPoint)result.RemoteEndPoint;
                foreach (var channel in _channels)
                {
                    var nic = channel.Nic;
                    if (nic.Index != result.PacketInformation.Interface ||
                        (!local.Equals(IPAddress.Any) && !nic.Address.Equals(local)) ||
                        (!multicast && !nic.Address.Equals(destination)) ||
                        !nic.Allows(source.Address, _context.Extra)) continue;
                    var current = _context.Publication();
                    var request = Search.Parse(data.AsSpan(0, result.ReceivedBytes), multicast, channel.Packets.Targets);
                    if (request is { } search)
                    {
                        var remote = new IPEndPoint(source.Address, source.Port);
                        _pending.Schedule(search, token, current.Generation, async (i, ct) =>
                            await channel.Sender.SendToAsync(channel.Packets.Response(i), SocketFlags.None, remote, ct));
                    }
                }
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize) { }
            catch (SocketException ex) when (!token.IsCancellationRequested)
            {
                _context.Log.Write($"SSDP 受信失敗 {ex.SocketErrorCode}", Level.Warning);
                await Task.Delay(1000, token);
            }
        }
    }

    private async Task AdvertiseAsync(CancellationToken token)
    {
        await NotifyAsync(true, token);
        await Task.Delay(150, token);
        while (!token.IsCancellationRequested)
        {
            await NotifyAsync(true, token);
            await Task.Delay(TimeSpan.FromSeconds(750), token);
        }
    }

    private async Task NotifyAsync(bool alive, CancellationToken token)
    {
        foreach (var channel in _channels)
        {
            try
            {
                foreach (var bytes in alive ? channel.Packets.Alive : channel.Packets.Bye)
                {
                    token.ThrowIfCancellationRequested();
                    await channel.Sender.SendToAsync(bytes, SocketFlags.None, Group, token);
                }
            }
            catch (SocketException ex) { _context.Log.Write($"SSDP 通知失敗 {ex.SocketErrorCode}", Level.Warning); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        foreach (var socket in _receivers) socket.Dispose();
        try
        {
            try { await Task.WhenAll(_loops); }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
            if (_loops.Count == 0) return;
            using var timeout = new CancellationTokenSource(1000);
            await NotifyAsync(false, timeout.Token);
            await Task.Delay(100, timeout.Token);
            await NotifyAsync(false, timeout.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            foreach (var channel in _channels) channel.Sender.Dispose();
            _stop.Dispose();
        }
    }
}
