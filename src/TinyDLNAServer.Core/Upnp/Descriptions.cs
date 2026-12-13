using System.Text;
using System.Xml.Linq;

namespace TinyDLNAServer;

internal static class Descriptions
{
    internal const string DirectoryService = "urn:schemas-upnp-org:service:ContentDirectory:1";
    internal const string ConnectionService = "urn:schemas-upnp-org:service:ConnectionManager:1";
    internal const string DeviceType = "urn:schemas-upnp-org:device:MediaServer:1";
    internal const string XmlType = "text/xml; charset=\"utf-8\"";
    internal static readonly byte[] SmallIcon = Resource(48);
    internal static readonly byte[] LargeIcon = Resource(120);
    internal static readonly byte[] DirectoryScpd = Scpd(true);
    internal static readonly byte[] ConnectionScpd = Scpd(false);

    private static byte[] Resource(int size)
    {
        using var stream = typeof(Descriptions).Assembly.GetManifestResourceStream(
            $"TinyDLNAServer.Core.Upnp.icon-{size}.png")!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal static byte[] Device(Settings settings, string origin, int configId)
    {
        XNamespace d = "urn:schemas-upnp-org:device-1-0";
        XNamespace dlna = "urn:schemas-dlna-org:device-1-0";
        XElement Icon(int n) => new(d + "icon", new XElement(d + "mimetype", "image/png"),
            new XElement(d + "width", n), new XElement(d + "height", n), new XElement(d + "depth", 32),
            new XElement(d + "url", $"/icons/icon-{n}.png"));
        XElement Service(string name, string type) => new(d + "service", new XElement(d + "serviceType", type),
            new XElement(d + "serviceId", $"urn:upnp-org:serviceId:{name}"),
            new XElement(d + "SCPDURL", $"/scpd/{name}.xml"), new XElement(d + "controlURL", $"/control/{name}"),
            new XElement(d + "eventSubURL", ""));
        var root = new XElement(d + "root", new XAttribute("configId", configId),
            new XAttribute(XNamespace.Xmlns + "dlna", dlna),
            new XElement(d + "specVersion", new XElement(d + "major", 1), new XElement(d + "minor", 1)),
            new XElement(d + "URLBase", origin + "/"),
            new XElement(d + "device", new XElement(d + "deviceType", DeviceType),
                new XElement(d + "friendlyName", settings.FriendlyName), new XElement(d + "manufacturer", "TinyDLNAServer"),
                new XElement(d + "modelName", "TinyDLNAServer"), new XElement(d + "UDN", $"uuid:{settings.ServerUuid}"),
                new XElement(dlna + "X_DLNADOC", "DMS-1.50"), new XElement(d + "iconList", Icon(48), Icon(120)),
                new XElement(d + "serviceList", Service("ContentDirectory", DirectoryService),
                    Service("ConnectionManager", ConnectionService))));
        return Encode(root);
    }

    private static byte[] Scpd(bool directory)
    {
        XNamespace s = "urn:schemas-upnp-org:service-1-0";
        var actions = new XElement(s + "actionList");
        var states = new XElement(s + "serviceStateTable");
        void State(string name, string dataType = "string", bool events = false, params string[] values) =>
            states.Add(new XElement(s + "stateVariable", new XAttribute("sendEvents", events ? "yes" : "no"),
                new XElement(s + "name", name), new XElement(s + "dataType", dataType),
                values.Length == 0 ? null : new XElement(s + "allowedValueList",
                    values.Select(v => new XElement(s + "allowedValue", v)))));

        void Action(string name, int inputs, params (string Name, string State)[] args) =>
            actions.Add(new XElement(s + "action", new XElement(s + "name", name),
                new XElement(s + "argumentList", args.Select((a, i) => new XElement(s + "argument",
                    new XElement(s + "name", a.Name), new XElement(s + "direction", i < inputs ? "in" : "out"),
                    new XElement(s + "relatedStateVariable", a.State))))));

        const string arg = "A_ARG_TYPE_";
        if (directory)
        {
            State("SearchCapabilities");
            State("SortCapabilities");
            State("SystemUpdateID", "ui4", true);
            State(arg + "ObjectID");
            State(arg + "BrowseFlag", "string", false, "BrowseMetadata", "BrowseDirectChildren");
            State(arg + "Filter");
            State(arg + "Index", "ui4");
            State(arg + "Count", "ui4");
            State(arg + "SortCriteria");
            State(arg + "Result");
            State(arg + "UpdateID", "ui4");
            Action("GetSearchCapabilities", 0, ("SearchCaps", "SearchCapabilities"));
            Action("GetSortCapabilities", 0, ("SortCaps", "SortCapabilities"));
            Action("GetSystemUpdateID", 0, ("Id", "SystemUpdateID"));
            Action("Browse", 6, ("ObjectID", arg + "ObjectID"), ("BrowseFlag", arg + "BrowseFlag"),
                ("Filter", arg + "Filter"), ("StartingIndex", arg + "Index"), ("RequestedCount", arg + "Count"),
                ("SortCriteria", arg + "SortCriteria"), ("Result", arg + "Result"), ("NumberReturned", arg + "Count"),
                ("TotalMatches", arg + "Count"), ("UpdateID", arg + "UpdateID"));
        }
        else
        {
            State("SourceProtocolInfo", events: true);
            State("SinkProtocolInfo", events: true);
            State("CurrentConnectionIDs", events: true);
            State(arg + "ConnectionStatus", "string", false, "OK", "ContentFormatMismatch", "InsufficientBandwidth",
                "UnreliableChannel", "Unknown");
            State(arg + "ConnectionManager");
            State(arg + "Direction", "string", false, "Input", "Output");
            State(arg + "ProtocolInfo");
            State(arg + "ConnectionID", "i4");
            State(arg + "AVTransportID", "i4");
            State(arg + "RcsID", "i4");
            Action("GetProtocolInfo", 0, ("Source", "SourceProtocolInfo"), ("Sink", "SinkProtocolInfo"));
            Action("GetCurrentConnectionIDs", 0, ("ConnectionIDs", "CurrentConnectionIDs"));
            Action("GetCurrentConnectionInfo", 1, ("ConnectionID", arg + "ConnectionID"), ("RcsID", arg + "RcsID"),
                ("AVTransportID", arg + "AVTransportID"), ("ProtocolInfo", arg + "ProtocolInfo"),
                ("PeerConnectionManager", arg + "ConnectionManager"), ("PeerConnectionID", arg + "ConnectionID"),
                ("Direction", arg + "Direction"), ("Status", arg + "ConnectionStatus"));
        }
        return Encode(new XElement(s + "scpd",
            new XElement(s + "specVersion", new XElement(s + "major", 1), new XElement(s + "minor", 0)),
            actions, states));
    }

    private static byte[] Encode(XElement xml) => Encoding.UTF8.GetBytes(
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + xml.ToString(SaveOptions.DisableFormatting));
}
