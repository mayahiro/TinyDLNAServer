using System.Collections.Frozen;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;

namespace TinyDLNAServer;

internal sealed record SharedRoot(Share Share, string Path, CancellationToken Revoked);
internal abstract record Entry(string Id, string Parent, string Title);
internal sealed record Container(string Id, string Parent, string Title, Entry[] Children) : Entry(Id, Parent, Title);
internal sealed record Video(string Id, string Parent, string Title, SharedRoot Root, string Path,
    VideoFormat Format, long Size, DateTime Modified) : Entry(Id, Parent, Title);

internal sealed record MediaCatalogSnapshot(FrozenDictionary<string, Container> Containers,
    FrozenDictionary<string, Video> Videos, string Fingerprint, uint SystemUpdateId)
{
    internal static readonly MediaCatalogSnapshot Empty = Create(new Container("0", "-1", "Root", []));

    internal static MediaCatalogSnapshot Create(Container top)
    {
        var folders = new Dictionary<string, Container>(StringComparer.Ordinal);
        var videos = new Dictionary<string, Video>(StringComparer.Ordinal);
        using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Index(top);
        return new(folders.ToFrozenDictionary(StringComparer.Ordinal), videos.ToFrozenDictionary(StringComparer.Ordinal),
            Convert.ToHexString(fingerprint.GetHashAndReset()), 0);

        void Index(Entry entry)
        {
            Append(entry.Id);
            Append(entry.Parent);
            Append(entry.Title);
            if (entry is Container folder)
            {
                folders.Add(entry.Id, folder);
                foreach (var child in folder.Children) Index(child);
            }
            else if (entry is Video video)
            {
                videos.Add(entry.Id, video);
                Span<byte> data = stackalloc byte[17];
                data[0] = (byte)video.Format;
                BitConverter.TryWriteBytes(data[1..], video.Size);
                BitConverter.TryWriteBytes(data[9..], video.Modified.Ticks);
                fingerprint.AppendData(data);
            }
        }

        void Append(string text)
        {
            fingerprint.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan()));
            fingerprint.AppendData([0, 0]);
        }
    }

    internal MediaCatalogSnapshot Following(MediaCatalogSnapshot previous) => this with
    {
        SystemUpdateId = Fingerprint == previous.Fingerprint ? previous.SystemUpdateId : unchecked(previous.SystemUpdateId + 1)
    };
}

internal interface ICatalogScanner
{
    MediaCatalogSnapshot Scan(SharedRoot[] roots, MediaSettings settings, CancellationToken stop);
}

internal sealed class CatalogScanner(IFileBoundaryVerifier boundary, ServerLog log) : ICatalogScanner
{
    private readonly record struct Candidate(string Path, VideoFormat Format, long Size, DateTime Modified);

    public MediaCatalogSnapshot Scan(SharedRoot[] roots, MediaSettings settings, CancellationToken stop)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var allowed = settings.Extensions.Select(e => VideoTypes.Find(e)).ToHashSet();
        List<Entry> shares = [];
        foreach (var root in roots)
        {
            stop.ThrowIfCancellationRequested();
            var folder = Walk(root, root.Path, "0", root.Share.Name, 0);
            if (folder != null) shares.Add(folder);
        }
        return MediaCatalogSnapshot.Create(new Container("0", "-1", "Root", [.. shares]));

        Container? Walk(SharedRoot root, string path, string parent, string name, int depth)
        {
            stop.ThrowIfCancellationRequested();
            var id = Identify(root, path, true);
            if (id == null) return null;
            List<Entry> items = [];
            try
            {
                if (boundary.ResolveDirectory(path) != path)
                {
                    log.Write($"走査中にフォルダの境界を確認できません {path}", Level.Warning);
                    return null;
                }
                var entries = new FileSystemEnumerable<Candidate>(path, static (ref FileSystemEntry e) =>
                    new Candidate(e.ToFullPath(), e.IsDirectory ? VideoFormat.None :
                        VideoTypes.Find(Path.GetExtension(e.FileName)), e.Length, e.LastWriteTimeUtc.UtcDateTime),
                    new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint })
                {
                    ShouldIncludePredicate = (ref FileSystemEntry e) =>
                    {
                        if (e.IsDirectory) return depth < 32;
                        var format = VideoTypes.Find(Path.GetExtension(e.FileName));
                        return format != VideoFormat.None && (allowed.Count == 0 || allowed.Contains(format));
                    }
                };

                foreach (var item in entries)
                {
                    stop.ThrowIfCancellationRequested();
                    if (item.Format == VideoFormat.None)
                    {
                        var child = Walk(root, item.Path, id, Path.GetFileName(item.Path), depth + 1);
                        if (child != null) items.Add(child);
                    }
                    else if (Identify(root, item.Path, false) is { } videoId)
                    {
                        items.Add(new Video(videoId, id, Path.GetFileNameWithoutExtension(item.Path), root,
                            item.Path, item.Format, item.Size, item.Modified));
                    }
                }
                if (boundary.ResolveDirectory(path) != path)
                {
                    log.Write($"走査中にフォルダの境界を確認できません {path}", Level.Warning);
                    return null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Write($"フォルダを読み取れません {ex.Message}", Level.Warning);
                return null;
            }
            if (depth > 0 && settings.HideEmptyFolders && items.Count == 0) return null;
            items.Sort(static (a, b) =>
            {
                int type = (a is Video).CompareTo(b is Video);
                if (type != 0) return type;
                int title = StringComparer.CurrentCultureIgnoreCase.Compare(a.Title, b.Title);
                return title != 0 ? title : string.CompareOrdinal(a.Id, b.Id);
            });
            return new Container(id, parent, name, [.. items]);
        }

        string? Identify(SharedRoot root, string path, bool folder)
        {
            var relative = path == root.Path ? "" : Path.GetRelativePath(root.Path, path);
            var input = root.Share.Id + "\0" + Settings.Normalize(relative).Replace(Path.DirectorySeparatorChar, '/');
            Span<byte> hash = stackalloc byte[32];
            int length = Encoding.UTF8.GetByteCount(input);
            Span<byte> data = length <= 1024 ? stackalloc byte[length] : new byte[length];
            Encoding.UTF8.GetBytes(input, data);
            SHA256.HashData(data, hash);
            var id = string.Concat(folder ? "c_" : "v_", System.Buffers.Text.Base64Url.EncodeToString(hash[..16]));
            if (used.Add(id)) return id;
            log.Write($"重複したメディア ID を除外しました {id}", Level.Error);
            return null;
        }
    }
}
