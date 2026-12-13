using System.Globalization;

namespace TinyDLNAServer;

internal readonly record struct ByteRange(int Status, long Offset, long Length)
{
    internal static ByteRange Parse(ReadOnlySpan<char> header, long size)
    {
        var full = new ByteRange(200, 0, size);
        var unsatisfied = new ByteRange(416, 0, 0);
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return full;
        var range = header[6..].Trim();
        int dash = range.IndexOf('-');
        if (dash < 0) return full;
        var end = range[(dash + 1)..];
        if (dash == 0)
        {
            if (!Number(end, out var length)) return full;
            if (length == 0 || size == 0) return unsatisfied;
            length = Math.Min(length, size);
            return new(206, size - length, length);
        }
        if (!Number(range[..dash], out var start)) return full;
        long last = size - 1;
        if (!end.IsEmpty)
        {
            if (!Number(end, out long requested) || requested < start) return full;
            last = Math.Min(last, requested);
        }
        return start >= size ? unsatisfied : new(206, start, last - start + 1);
    }

    private static bool Number(ReadOnlySpan<char> value, out long number) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
}
