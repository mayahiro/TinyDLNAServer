using System.Net;
using System.Net.Sockets;

namespace TinyDLNAServer;

internal sealed class PendingSearches
{
    private readonly Lock _gate = new();
    private int _active;
    private TaskCompletionSource? _drained;

    internal bool Schedule(Search query, CancellationToken network, CancellationToken generation, Func<int, CancellationToken, Task> send)
    {
        lock (_gate)
        {
            if (_drained != null || _active >= 64) return false;
            _active++;
        }
        _ = RespondAsync(query, network, generation, send);
        return true;
    }

    // Seal admission before cancellation so a receiver cannot register work after the final send.
    internal Task Close()
    {
        lock (_gate)
        {
            _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_active == 0) _drained.TrySetResult();
            return _drained.Task;
        }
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
        finally
        {
            lock (_gate)
                if (--_active == 0) _drained?.TrySetResult();
        }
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
        bool advertise = _context.Bindings.Any(nic => nic.CanMulticast);
        // Unix multicast needs a shared wildcard socket. Unicast-only hosts can bind each address directly.
        bool shareReceiver = !OperatingSystem.IsWindows() && advertise;
        foreach (var nic in _context.Bindings)
        {
            if (!nic.CanMulticast)
                _context.Log.Write($"SSDP 自動検出制限あり {nic.Address} マルチキャスト対象外", Level.Warning);
            try { AddChannel(nic, shareReceiver); }
            catch (SocketException ex) when (!nic.CanMulticast)
            {
                _context.Log.Write($"SSDP ユニキャスト利用不可 {nic.Address} {ex.SocketErrorCode}", Level.Warning);
            }
        }
        foreach (var receiver in _receivers) _loops.Add(ReceiveAsync(receiver, _stop.Token));
        if (advertise) _loops.Add(AdvertiseAsync(_stop.Token));
    }

    private void AddChannel(Binding nic, bool shareReceiver)
    {
        var address = nic.Address;
        var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            sender.Bind(new IPEndPoint(address, 0));
            var receiver = !shareReceiver ? Receiver(address) :
                _receivers.Count == 0 ? Receiver(IPAddress.Any) : _receivers[0];
            if (nic.CanMulticast)
            {
                sender.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                sender.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
                receiver.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                    new MulticastOption(Group.Address, address));
            }
            var packets = new Advertisements(_context.Settings, address, _context.BootId, _context.ConfigId);
            _channels.Add(new Channel(nic, sender, packets));
        }
        catch
        {
            sender.Dispose();
            throw;
        }
    }

    private Socket Receiver(IPAddress local)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.ExclusiveAddressUse = false;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            socket.Bind(new IPEndPoint(local, 1900));
            _receivers.Add(socket);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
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
                        (multicast ? !nic.CanMulticast : !nic.Address.Equals(destination)) ||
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
            if (!channel.Nic.CanMulticast) continue;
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
        using var timeout = new CancellationTokenSource(1000);
        var drained = _pending.Close();
        _stop.Cancel();
        foreach (var socket in _receivers) socket.Dispose();
        try
        {
            try { await Task.WhenAll(_loops).WaitAsync(timeout.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
            timeout.Token.ThrowIfCancellationRequested();
            await drained.WaitAsync(timeout.Token);
            if (_loops.Count == 0 || !_channels.Any(c => c.Nic.CanMulticast)) return;
            await NotifyAsync(false, timeout.Token);
            await Task.Delay(100, timeout.Token);
            await NotifyAsync(false, timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            _context.Log.Write("SSDP の停止処理が制限時間を超えました", Level.Warning);
        }
        finally
        {
            foreach (var channel in _channels) channel.Sender.Dispose();
            _stop.Dispose();
        }
    }
}
