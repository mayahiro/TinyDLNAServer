using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace TinyDLNAServer;

// netlistmgr.h uses dual interfaces. Reserve all four IDispatch slots before
// the typed methods. Unused slots are intentionally never invoked.
[GeneratedComInterface, Guid("00020400-0000-0000-C000-000000000046")]
internal partial interface IDispatchSlots
{
    void GetTypeInfoCount();
    void GetTypeInfo();
    void GetIdsOfNames();
    void Invoke();
}

[GeneratedComInterface, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B")]
internal partial interface INetworkListManager : IDispatchSlots
{
    void GetNetworks();
    void GetNetwork();
    void GetNetworkConnections(out IEnumNetworkConnections connections);
}

[GeneratedComInterface, Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B")]
internal partial interface IEnumNetworkConnections : IDispatchSlots
{
    void NewEnum();
    [PreserveSig]
    int Next(uint count, out INetworkConnection? connection, out uint fetched);
}

[GeneratedComInterface, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B")]
internal partial interface INetworkConnection : IDispatchSlots
{
    void GetNetwork(out INetwork network);
    void IsConnectedToInternet();
    void IsConnected();
    void GetConnectivity(out int connectivity);
    void GetConnectionId();
    void GetAdapterId(out Guid adapter);
}

[GeneratedComInterface, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B")]
internal partial interface INetwork : IDispatchSlots
{
    void GetName();
    void SetName();
    void GetDescription();
    void SetDescription();
    void GetNetworkId();
    void GetDomainType();
    void GetNetworkConnections();
    void GetTimeCreatedAndConnected();
    void IsConnectedToInternet();
    void IsConnected();
    void GetConnectivity();
    void GetCategory(out int category);
}

[GeneratedComInterface, Guid("B196B284-BAB4-101A-B69C-00AA00341D07")]
internal partial interface IConnectionPointContainer
{
    void EnumConnectionPoints();
    void FindConnectionPoint(in Guid iid, out IConnectionPoint point);
}

[GeneratedComInterface, Guid("B196B286-BAB4-101A-B69C-00AA00341D07")]
internal partial interface IConnectionPoint
{
    void GetConnectionInterface();
    void GetConnectionPointContainer();
    void Advise(INetworkEvents sink, out uint cookie);
    void Unadvise(uint cookie);
}

[GeneratedComInterface, Guid("DCB00004-570F-4A9B-8D69-199FDBA5723B")]
internal partial interface INetworkEvents
{
    void NetworkAdded(Guid id);
    void NetworkDeleted(Guid id);
    void NetworkConnectivityChanged(Guid id, int connectivity);
    void NetworkPropertyChanged(Guid id, int flags);
}

[GeneratedComClass]
internal sealed partial class NetworkEvents(Action changed) : INetworkEvents
{
    public void NetworkAdded(Guid id) => changed();
    public void NetworkDeleted(Guid id) => changed();
    public void NetworkConnectivityChanged(Guid id, int connectivity) => changed();
    public void NetworkPropertyChanged(Guid id, int flags)
    {
        if ((flags & 0x11) != 0) changed(); // connection or category
    }
}

internal static class NetworkProfiles
{
    internal static void AddConnection(Dictionary<Guid, Profile> profiles, INetworkConnection connection)
    {
        connection.GetConnectivity(out int connectivity);
        // Only NLM_CONNECTIVITY_DISCONNECTED is inactive. A local-only LAN is eligible.
        if (connectivity == 0) return;
        connection.GetAdapterId(out var adapter);
        connection.GetNetwork(out var network);
        network.GetCategory(out int category);
        var profile = category switch
        {
            0 => Profile.Public,
            1 => Profile.Private,
            2 => Profile.DomainAuthenticated,
            _ => Profile.Unknown
        };
        if (profiles.TryGetValue(adapter, out var previous) && previous != profile) profile = Profile.Unknown;
        profiles[adapter] = profile;
    }
}

[SupportedOSPlatform("windows")]
internal sealed partial class NetworkList(ServerLog log) : INetworkProfileProvider, INetworkChangeMonitor
{
    private static readonly Guid ClassId = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");
    private static readonly Guid ManagerId = new("DCB00000-570F-4A9B-8D69-199FDBA5723B");
    private static readonly Guid EventId = new("DCB00004-570F-4A9B-8D69-199FDBA5723B");
    private INetworkListManager? _manager;
    private IConnectionPoint? _point;
    private uint _cookie;
    private bool _initialized;

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, int model);
    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();
    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid,
        out INetworkListManager manager);

    // Subscribe and Dispose run on the same MTA thread for the entire host lifetime.
    public void Subscribe(Action changed)
    {
        try
        {
            Marshal.ThrowExceptionForHR(CoInitializeEx(0, 0));
            _initialized = true;
            Marshal.ThrowExceptionForHR(CoCreateInstance(ClassId, 0, 1 | 4, ManagerId, out var manager));
            ((IConnectionPointContainer)manager).FindConnectionPoint(EventId, out var point);
            point.Advise(new NetworkEvents(changed), out _cookie);
            _point = point;
            _manager = manager;
        }
        catch (Exception ex) { log.Write($"ネットワーク監視を開始できません {ex.Message}", Level.Error); }
    }

    public IReadOnlyDictionary<Guid, Profile> Read()
    {
        var result = new Dictionary<Guid, Profile>();
        if (_manager == null) return result;
        try
        {
            _manager.GetNetworkConnections(out var connections);
            while (true)
            {
                int hr = connections.Next(1, out var connection, out var fetched);
                Marshal.ThrowExceptionForHR(hr);
                if (hr == 1 && fetched == 0) break;
                if (hr != 0 || fetched != 1 || connection == null) throw new InvalidDataException("NLM");
                NetworkProfiles.AddConnection(result, connection);
            }
        }
        catch (Exception ex)
        {
            result.Clear();
            log.Write($"ネットワークの種類を判定できません {ex.Message}", Level.Warning);
        }
        return result;
    }

    public void Dispose()
    {
        try { _point?.Unadvise(_cookie); }
        catch (COMException ex) { log.Write($"監視の解除に失敗しました {ex.Message}", Level.Warning); }
        finally
        {
            _manager = null;
            _point = null;
            if (_initialized) CoUninitialize();
            _initialized = false;
        }
    }
}
