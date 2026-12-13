namespace TinyDLNAServer;

internal enum VideoFormat : byte { None, Mp4, M4v, Mkv, Ts, M2ts, Mts, Mpg, Mpeg, Avi, Mov, Webm, Wmv }

internal static class VideoTypes
{
    internal const string Features = "DLNA.ORG_OP=01;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000";
    private static readonly (string Extension, string Mime)[] Types =
    [
        ("", ""), ("mp4", "video/mp4"), ("m4v", "video/mp4"), ("mkv", "video/x-matroska"),
        ("ts", "video/vnd.dlna.mpeg-tts"), ("m2ts", "video/vnd.dlna.mpeg-tts"), ("mts", "video/vnd.dlna.mpeg-tts"),
        ("mpg", "video/mpeg"), ("mpeg", "video/mpeg"), ("avi", "video/x-msvideo"), ("mov", "video/quicktime"),
        ("webm", "video/webm"), ("wmv", "video/x-ms-wmv")
    ];

    internal static string Protocols { get; } =
        string.Join(',', Types.Skip(1).Select(t => $"http-get:*:{t.Mime}:*").Distinct());
    internal static string Extension(this VideoFormat format) => Types[(int)format].Extension;
    internal static string Mime(this VideoFormat format) => Types[(int)format].Mime;

    internal static VideoFormat Find(ReadOnlySpan<char> extension)
    {
        if (extension.StartsWith('.')) extension = extension[1..];
        for (int i = 1; i < Types.Length; i++)
            if (extension.Equals(Types[i].Extension, StringComparison.OrdinalIgnoreCase)) return (VideoFormat)i;
        return VideoFormat.None;
    }
}
