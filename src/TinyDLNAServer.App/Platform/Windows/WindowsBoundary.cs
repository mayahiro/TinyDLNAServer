using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace TinyDLNAServer;

[SupportedOSPlatform("windows")]
internal sealed partial class WindowsBoundary : IFileBoundaryVerifier
{
    public string? ResolveDirectory(string path)
    {
        if (!Directory.Exists(path)) return null;
        const int backupSemantics = 0x02000000;
        using var handle = CreateFileW(path, 0, 7, 0, 3, backupSemantics, 0);
        return handle.IsInvalid ? null : FinalPath(handle);
    }

    public bool IsWithinRoot(SafeFileHandle handle, string canonicalRoot, string expectedPath) =>
        FileBoundary.Matches(FinalPath(handle), canonicalRoot, expectedPath);

    private static unsafe string? FinalPath(SafeFileHandle handle)
    {
        Span<char> buffer = stackalloc char[512];
        uint length;
        fixed (char* p = buffer) length = GetFinalPathNameByHandleW(handle, p, (uint)buffer.Length, 0);
        if (length >= buffer.Length && length <= 32768)
        {
            buffer = new char[length];
            fixed (char* p = buffer) length = GetFinalPathNameByHandleW(handle, p, length, 0);
        }
        if (length == 0 || length >= buffer.Length) return null;
        return Path.TrimEndingDirectorySeparator(new string(buffer[..(int)length]));
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint attributes, nint template);

    [LibraryImport("kernel32.dll")]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle file, char* path, uint size, uint flags);
}
