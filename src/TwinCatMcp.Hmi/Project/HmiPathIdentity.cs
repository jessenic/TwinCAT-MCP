using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TwinCatMcp.Hmi.Project;

/// <summary>
/// Decides whether two paths name the same file or folder. The same HMI project folder reaches the tools under many
/// spellings: 8.3 short names (the IDE passes C:\Users\EXAMPL~1\...), a directory junction or subst drive, a UNC admin
/// share (\\localhost\c$\Projects\ExampleHmi\...) or a mapped network drive. A plain string compare treats each as a different
/// project, which hid the IDE's engineering server and made an open project look closed (Mode=Files). Two checks are
/// combined: the final path Windows resolves for an open handle (GetFinalPathNameByHandle: junctions, symlinks, subst
/// and short names collapse to one spelling), and the file identity (volume serial number plus file index), which
/// also matches a folder reached through an SMB share of the same disk. Windows only; elsewhere the full paths are
/// compared.
/// </summary>
public static class HmiPathIdentity
{
    /// <summary>
    /// The canonical spelling of a path: full, no trailing separator, short names expanded and, when the path exists,
    /// resolved through junctions, symlinks and subst drives to its final path. A UNC final path is returned as
    /// \\server\share\...; a path that cannot be opened keeps its expanded full form.
    /// </summary>
    public static string Normalize(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!OperatingSystem.IsWindows())
            return full;
        if (full.Contains('~'))
            full = LongPath(full);
        return TryGetFinalPath(full, out var final) ? final : full;
    }

    /// <summary>
    /// True when <paramref name="a"/> and <paramref name="b"/> are the same file or folder: equal canonical paths
    /// (case-insensitive) or, failing that, the same volume serial number and file index. False when either cannot be
    /// opened and the spellings differ; that is "not known to be the same", not proof of a different folder.
    /// </summary>
    public static bool Same(string a, string b)
    {
        if (string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase))
            return true;
        return TryGetFileId(a, out var idA) && TryGetFileId(b, out var idB) && idA == idB;
    }

    /// <summary>
    /// The final path of an existing file or folder (GetFinalPathNameByHandle, \\?\ prefix removed, \\?\UNC\ turned
    /// back into \\). False when it cannot be opened, e.g. it does not exist or access is denied.
    /// </summary>
    public static bool TryGetFinalPath(string path, out string finalPath)
    {
        finalPath = "";
        if (!OperatingSystem.IsWindows())
            return false;
        using var handle = Open(path);
        if (handle is null)
            return false;
        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandle(handle, buffer, buffer.Capacity, 0);
        if (length >= buffer.Capacity)
        {
            buffer = new StringBuilder(length + 1);
            length = GetFinalPathNameByHandle(handle, buffer, buffer.Capacity, 0);
        }
        if (length <= 0 || length >= buffer.Capacity)
            return false;
        var text = buffer.ToString(0, length);
        if (text.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            text = @"\\" + text[@"\\?\UNC\".Length..];
        else if (text.StartsWith(@"\\?\", StringComparison.Ordinal))
            text = text[@"\\?\".Length..];
        finalPath = Path.TrimEndingDirectorySeparator(text);
        return true;
    }

    /// <summary>
    /// The file identity: volume serial number and 64-bit file index. Over SMB the server reports its own disk's values,
    /// which is what makes \\localhost\c$\X equal to C:\X. A zero index (some network file systems) counts as unknown.
    /// </summary>
    public static bool TryGetFileId(string path, out (uint Volume, ulong Index) id)
    {
        id = default;
        if (!OperatingSystem.IsWindows())
            return false;
        using var handle = Open(path);
        if (handle is null || !GetFileInformationByHandle(handle, out var info))
            return false;
        var index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        if (index == 0)
            return false;
        id = (info.VolumeSerialNumber, index);
        return true;
    }

    private static string LongPath(string path)
    {
        var buffer = new StringBuilder(1024);
        var length = GetLongPathName(path, buffer, buffer.Capacity);
        return length > 0 && length < buffer.Capacity ? Path.TrimEndingDirectorySeparator(buffer.ToString()) : path;
    }

    /// <summary>
    /// A handle for querying only: no read or write access, every share mode (an open IDE keeps its files open) and
    /// backup semantics, which is what lets CreateFile open a directory.
    /// </summary>
    private static SafeFileHandle? Open(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        var handle = CreateFile(full, 0, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        return handle;
    }

    private const uint FileShareAll = 0x1 | 0x2 | 0x4; // read, write, delete
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
    private static extern int GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetLongPathNameW")]
    private static extern int GetLongPathName(string shortPath, StringBuilder longPath, int bufferLength);
}
