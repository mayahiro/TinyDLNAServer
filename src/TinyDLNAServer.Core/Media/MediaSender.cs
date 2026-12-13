using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace TinyDLNAServer;

internal sealed class MediaSender(int limit, IFileBoundaryVerifier boundary, ServerLog log)
{
    internal const int MaxChunkSize = 64 * 1024;
    private readonly SemaphoreSlim _streams = new(limit, limit);
    private int _completed;

    internal async Task SendAsync(HttpContext context, MediaCatalogSnapshot snapshot, string path,
        CancellationToken stopping)
    {
        var response = context.Response;
        if (!_streams.Wait(0)) { response.StatusCode = 503; return; }
        try
        {
            // "/media/" + 24 characters + "." + extension
            if (path.Length < 33 || path[31] != '.' ||
                !snapshot.Videos.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(path.AsSpan(7, 24), out var item)
                || !path.AsSpan(32).Equals(item.Format.Extension(), StringComparison.OrdinalIgnoreCase))
            {
                response.StatusCode = 404;
                return;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, item.Root.Revoked, stopping);
            var token = linked.Token;
            token.ThrowIfCancellationRequested();
            using var revoke = item.Root.Revoked.Register(static c => ((HttpContext)c!).Abort(), context);
            using var file = File.OpenHandle(item.Path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (!boundary.IsWithinRoot(file, item.Root.Path, item.Path))
            {
                response.StatusCode = 404;
                return;
            }

            var size = RandomAccess.GetLength(file);
            var modified = File.GetLastWriteTimeUtc(file);
            var etag = $"\"{size:x}-{modified.Ticks:x}\"";
            var lastModified = modified.ToString("R", CultureInfo.InvariantCulture);
            var request = context.Request;
            var ifRange = request.Headers.IfRange;
            bool head = HttpMethods.IsHead(request.Method);
            bool match = ifRange.Count == 0 || ifRange.Count == 1 && (ifRange[0] == etag || ifRange[0] == lastModified);
            var range = head || !match || request.Headers.Range.Count != 1
                ? new ByteRange(200, 0, size) : ByteRange.Parse(request.Headers.Range[0], size);
            response.StatusCode = range.Status;
            response.ContentType = item.Format.Mime();
            response.ContentLength = range.Length;
            var headers = response.Headers;
            headers.AcceptRanges = "bytes";
            headers.ETag = etag;
            headers.LastModified = lastModified;
            var modes = request.Headers["transferMode.dlna.org"];
            string? mode = modes.Count == 1 ? modes[0] : null;
            headers["transferMode.dlna.org"] = string.Equals(mode, "Background", StringComparison.OrdinalIgnoreCase)
                ? "Background" : string.Equals(mode, "Interactive", StringComparison.OrdinalIgnoreCase)
                    ? "Interactive" : "Streaming";
            headers["contentFeatures.dlna.org"] = VideoTypes.Features;
            if (range.Status == 416)
            {
                headers.ContentRange = $"bytes */{size}";
                return;
            }
            if (range.Status == 206)
                headers.ContentRange = $"bytes {range.Offset}-{range.Offset + range.Length - 1}/{size}";
            if (head) return;

            await response.StartAsync(token);
            var writer = response.BodyWriter;
            long offset = range.Offset;
            long remaining = range.Length;
            while (remaining > 0)
            {
                int wanted = (int)Math.Min(remaining, MaxChunkSize);
                var memory = writer.GetMemory(wanted);
                int read = await RandomAccess.ReadAsync(file, memory[..Math.Min(memory.Length, wanted)], offset, token);
                if (read == 0) { context.Abort(); return; }
                token.ThrowIfCancellationRequested();
                writer.Advance(read);
                remaining -= read;
                offset += read;
                var result = await writer.FlushAsync(token);
                if (result.IsCanceled || result.IsCompleted) return;
            }
        }
        catch (OperationCanceledException) { context.Abort(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Write($"配信を終了しました {ex.GetType().Name}", Level.Debug);
            if (response.HasStarted) context.Abort();
            else response.StatusCode = 404;
        }
        finally
        {
            _streams.Release();
            if (log.DebugEnabled && Interlocked.Increment(ref _completed) % 100 == 0)
                log.Sample("動画要求 100 件経過");
        }
    }
}
