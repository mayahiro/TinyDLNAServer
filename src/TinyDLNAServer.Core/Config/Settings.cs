using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;

namespace TinyDLNAServer;

internal sealed record Share(string Name, string Path, string? Id = null);
internal sealed record NetworkSettings
{
    public int Port { get; set; } = 8200;
    public string Mode { get; set; } = "auto";
    public string[] BindAddresses { get; set; } = [];
    public string[] Interfaces { get; set; } = [];
    public string[] ExcludeInterfaces { get; set; } = [];
    public string[] AllowedCidrs { get; set; } = [];

    internal bool SameScope(NetworkSettings other) =>
        Mode == other.Mode && BindAddresses.SequenceEqual(other.BindAddresses) &&
        Interfaces.SequenceEqual(other.Interfaces) && ExcludeInterfaces.SequenceEqual(other.ExcludeInterfaces) &&
        AllowedCidrs.SequenceEqual(other.AllowedCidrs);
}

internal sealed record MediaSettings
{
    public bool HideEmptyFolders { get; set; } = true;
    public bool FollowSymlinks { get; set; }
    public bool WatchFileSystem { get; set; } = true;
    public string[] Extensions { get; set; } = [];
}

internal sealed record Limits(int MaxConcurrentConnections = 64, int MaxConcurrentMediaStreams = 16,
    int MaxConcurrentBrowseRequests = 8);
internal sealed record LogSettings(string Level = "Information", int MaxFileSizeMb = 5, int MaxRetainedFiles = 3);

internal sealed record Settings
{
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }
    public string FriendlyName { get; set; } = "TinyDLNAServer";
    public Guid? ServerUuid { get; set; }
    public Share[] Shares { get; set; } = [];
    public NetworkSettings Network { get; set; } = new();
    public MediaSettings Media { get; set; } = new();
    public Limits Limits { get; set; } = new();
    public LogSettings Logging { get; set; } = new();

    internal static string FileName => Path.Combine(AppContext.BaseDirectory, "config.jsonc");

    internal static bool CreateTemplate(string file)
    {
        if (File.Exists(file)) return false;
        var defaults = new Settings { ServerUuid = Guid.NewGuid() };
        var json = JsonSerializer.Serialize(defaults, SettingsJson.Default.Settings)
            .Replace("  \"shares\":", """
                  // 共有例 [{"name": "動画", "path": "D:/Videos", "id": "videos"}]
                  // 保存後にトレイから「設定を再読み込み」を選んでください
                  "shares":
                """, StringComparison.Ordinal)
            .Replace("  \"network\":", """
                  // auto は Windows のプライベートネットワークのみを選択します
                  "network":
                """, StringComparison.Ordinal);
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(Encoding.UTF8.GetBytes(json));
        return true;
    }

    internal static Settings Load(string file)
    {
        using var stream = File.OpenRead(file);
        var config = JsonSerializer.Deserialize(stream, SettingsJson.Default.Settings)
            ?? throw new InvalidDataException("設定が空です");
        return config.Validate(Path.GetDirectoryName(Path.GetFullPath(file))!);
    }

    internal Settings Validate(string directory)
    {
        static void Require(bool valid, string field)
        {
            if (!valid) throw new InvalidDataException($"設定値が不正です ({field})");
        }

        static bool Label(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 255 || value.Any(char.IsControl)) return false;
            try { XmlConvert.VerifyXmlChars(value); return true; }
            catch (XmlException) { return false; }
        }

        if (Network is null || Media is null || Limits is null || Logging is null || Shares is null ||
            Network.BindAddresses is null || Network.Interfaces is null || Network.ExcludeInterfaces is null ||
            Network.AllowedCidrs is null || Media.Extensions is null)
            throw new InvalidDataException("必須の設定項目に null は指定できません");
        var n = Network;
        Require(Label(FriendlyName), "friendlyName");
        Require(ServerUuid != Guid.Empty, "serverUuid");
        Require(n.Port is > 0 and <= 65535, "network.port");
        Require(n.Mode == "auto" || n.Mode == "explicit" && (n.BindAddresses.Length > 0 || n.Interfaces.Length > 0),
            "network.mode");
        Require(n.Interfaces.All(Label) && n.ExcludeInterfaces.All(Label), "interfaces");
        Require(n.BindAddresses.All(Ipv4.IsBinding), "bindAddresses");
        Require(n.AllowedCidrs.All(Ipv4.IsCidr), "allowedCidrs");
        Require(Limits.MaxConcurrentConnections is > 0 and <= 1024 &&
                Limits.MaxConcurrentBrowseRequests is > 0 and <= 256 &&
                Limits.MaxConcurrentMediaStreams is > 0 and <= 256, "limits");
        Require(Logging.Level is "Debug" or "Information" or "Warning" or "Error" &&
                Logging.MaxFileSizeMb is > 0 and <= 1024 && Logging.MaxRetainedFiles is > 0 and <= 100, "logging");
        Require(!Media.FollowSymlinks, "followSymlinks");
        Require(Media.Extensions.All(e => !string.IsNullOrWhiteSpace(e) && VideoTypes.Find(e) != VideoFormat.None),
            "extensions");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Share[] shares = new Share[Shares.Length];
        for (int i = 0; i < shares.Length; i++)
        {
            var share = Shares[i] ?? throw new InvalidDataException("共有が空です");
            Require(Label(share.Name) && names.Add(share.Name), "shares.name");
            Require(!string.IsNullOrWhiteSpace(share.Path), "shares.path");
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(share.Path, directory));
            Require(paths.Add(path), "shares.path");
            var id = share.Id ?? HashPath(path);
            Require(Label(id) && ids.Add(id), "shares.id");
            shares[i] = share with { Path = path, Id = id };
        }

        return this with { Shares = shares, ServerUuid = ServerUuid ?? StableUuid(directory) };
    }

    internal static string HashPath(string path) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(path))).AsSpan(0, 8));

    internal static string Normalize(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;

    private static Guid StableUuid(string directory)
    {
        // UUIDv5 in the URL namespace. SHA-1 here identifies a name, never a credential.
        var ns = new Guid("6ba7b811-9dad-11d1-80b4-00c04fd430c8").ToByteArray(bigEndian: true);
        var name = Encoding.UTF8.GetBytes($"file://{Environment.MachineName}/{Normalize(directory)}");
        var bytes = SHA1.HashData([.. ns, .. name]);
        bytes[6] = (byte)((bytes[6] & 15) | 0x50);
        bytes[8] = (byte)((bytes[8] & 63) | 0x80);
        return new Guid(bytes.AsSpan(0, 16), bigEndian: true);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip, PropertyNameCaseInsensitive = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(Settings))]
internal partial class SettingsJson : JsonSerializerContext { }
