using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TinyDLNAServer;

// No automatic LAN publication without a Windows profile.
internal sealed partial class DevelopmentPlatform : IFileBoundaryVerifier, INetworkProfileProvider
{
    public IReadOnlyDictionary<Guid, Profile> Read() => new Dictionary<Guid, Profile>();

    public string? ResolveDirectory(string path)
    {
        if (!Directory.Exists(path)) return null;
        var value = realpath(path, 0);
        try { return Marshal.PtrToStringUTF8(value); }
        finally { free(value); }
    }

    public unsafe bool IsWithinRoot(SafeFileHandle handle, string canonicalRoot, string expectedPath)
    {
        string? final = null;
        if (OperatingSystem.IsMacOS())
        {
            byte* path = stackalloc byte[1024];
            // Darwin arm64 passes the variadic F_GETPATH buffer on the stack.
            const int getPath = 50;
            int result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? FcntlArm64(handle, getPath, 0, 0, 0, 0, 0, 0, path)
                : fcntl(handle, getPath, path);
            if (result == 0) final = Marshal.PtrToStringUTF8((nint)path);
        }
        else if (OperatingSystem.IsLinux())
        {
            final = File.ResolveLinkTarget($"/proc/self/fd/{handle.DangerousGetHandle()}", false)?.FullName;
        }
        return FileBoundary.Matches(final, canonicalRoot, expectedPath);
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint realpath(string path, nint buffer);
    [LibraryImport("libc")]
    private static partial void free(nint memory);
    [LibraryImport("libc", EntryPoint = "fcntl")]
    private static unsafe partial int FcntlArm64(SafeFileHandle file, int command, nint x2, nint x3,
        nint x4, nint x5, nint x6, nint x7, byte* buffer);
    [LibraryImport("libc")]
    private static unsafe partial int fcntl(SafeFileHandle file, int command, byte* buffer);
}
