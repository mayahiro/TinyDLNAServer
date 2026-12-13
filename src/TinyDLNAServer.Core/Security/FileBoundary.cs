using Microsoft.Win32.SafeHandles;

namespace TinyDLNAServer;

internal interface IFileBoundaryVerifier
{
    string? ResolveDirectory(string path);
    bool IsWithinRoot(SafeFileHandle handle, string canonicalRoot, string expectedPath);
}

internal static class FileBoundary
{
    internal static bool Matches(string? finalPath, string root, string expected)
    {
        if (finalPath == null || !string.Equals(finalPath, expected, StringComparison.Ordinal)) return false;
        return finalPath.Length > root.Length && finalPath.StartsWith(root, StringComparison.Ordinal) &&
            (Path.EndsInDirectorySeparator(root) || finalPath[root.Length] == Path.DirectorySeparatorChar);
    }
}
