using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TwinCatMcp.Hmi.Authoring;

namespace TwinCatMcp.Hmi.Files;

/// <summary>
/// The file changes of one Files-mode operation, undoable as a unit: planned registry texts written atomically,
/// files created, copied or moved. <see cref="RollBack"/> undoes them in reverse order, each only while the file
/// still has what this transaction left there (never over someone else's change), and returns what it could not undo.
/// </summary>
public sealed class HmiFilesTransaction
{
    private readonly List<Action> _undo = [];
    private readonly List<string> _undoLabels = [];
    private readonly List<string> _createdDirectories = [];

    /// <summary>What was written: url, hash before (null for a new file), hash after.</summary>
    public List<(string Url, string? Before, string After, string? Diff)> Written { get; } = [];

    /// <summary>Folders this transaction created (full paths), outermost first.</summary>
    public IReadOnlyList<string> CreatedDirectories => _createdDirectories;

    /// <summary>
    /// Writes the planned files that change. A file whose hash changed since it was planned stops the write with
    /// <see cref="IOException"/> (the caller rolls back).
    /// </summary>
    public void Write(IEnumerable<HmiPlannedFile> plan)
    {
        foreach (var file in plan.Where(f => f.Changes))
        {
            var bytes = file.Encode();
            var after = HmiFileText.Hash(bytes);
            if (file.IsNew)
            {
                EnsureDirectory(Path.GetDirectoryName(file.FullPath)!);
                using (var stream = new FileStream(file.FullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(bytes);
                Remember(file.Url, () => DeleteIfHash(file.FullPath, after));
            }
            else
            {
                var previous = File.ReadAllBytes(file.FullPath);
                if (HmiFileText.Hash(previous) != file.Original!.Sha256)
                    throw new IOException($"'{file.Url}' changed while the operation was planned.");
                HmiWriteCoordinator.WriteAtomically(file.FullPath, bytes);
                Remember(file.Url, () =>
                {
                    if (HmiFileText.Hash(File.ReadAllBytes(file.FullPath)) != after)
                        throw new IOException("changed since");
                    HmiWriteCoordinator.WriteAtomically(file.FullPath, previous);
                });
            }
            Written.Add((file.Url, file.Original?.Sha256, after, file.IsNew ? null : HmiUnifiedDiff.Create(file.Before!, file.NewText, file.Url)));
        }
    }

    /// <summary>Copies a file to a path that must not exist yet (creating folders); undone by deleting the copy.</summary>
    public void CopyNew(string source, string destination, string url)
    {
        EnsureDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: false);
        var hash = HmiFileText.Hash(File.ReadAllBytes(destination));
        Remember(url, () => DeleteIfHash(destination, hash));
    }

    /// <summary>Moves a file to a path that must not exist yet (creating folders); undone by moving it back.</summary>
    public void Move(string source, string destination, string url)
    {
        EnsureDirectory(Path.GetDirectoryName(destination)!);
        File.Move(source, destination, overwrite: false);
        Remember(url, () =>
        {
            if (File.Exists(source))
                throw new IOException("the old path is taken");
            File.Move(destination, source, overwrite: false);
        });
    }

    /// <summary>Undoes everything in reverse order; returns the labels (urls) that could not be undone.</summary>
    public List<string> RollBack()
    {
        var failed = new List<string>();
        for (var i = _undo.Count - 1; i >= 0; i--)
        {
            try { _undo[i](); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed.Add(_undoLabels[i]); }
        }
        for (var i = _createdDirectories.Count - 1; i >= 0; i--)
        {
            try
            {
                if (Directory.Exists(_createdDirectories[i]) && !Directory.EnumerateFileSystemEntries(_createdDirectories[i]).Any())
                    Directory.Delete(_createdDirectories[i]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        _undo.Clear();
        _undoLabels.Clear();
        return failed;
    }

    private void Remember(string label, Action undo)
    {
        _undo.Add(undo);
        _undoLabels.Add(label);
    }

    private static void DeleteIfHash(string path, string hash)
    {
        if (!File.Exists(path))
            return;
        if (HmiFileText.Hash(File.ReadAllBytes(path)) != hash)
            throw new IOException("changed since");
        File.Delete(path);
    }

    private void EnsureDirectory(string directory)
    {
        var missing = new Stack<string>();
        for (var d = directory; !string.IsNullOrEmpty(d) && !Directory.Exists(d); d = Path.GetDirectoryName(d))
            missing.Push(d);
        while (missing.Count > 0)
        {
            var d = missing.Pop();
            Directory.CreateDirectory(d);
            _createdDirectories.Add(d);
        }
    }
}

/// <summary>
/// Sends files and folders to the Windows Recycle Bin without any UI (SHFileOperation with FOF_ALLOWUNDO, no
/// confirmation, no error dialog, no progress). Files mode's delete and move use it, so a deleted HMI item can be
/// restored from the Recycle Bin as well as from the hmi-trash backup.
/// </summary>
public static class HmiRecycleBin
{
    /// <summary>
    /// Recycles the paths in one operation. Returns null on success, else why not (some paths may then be gone;
    /// the caller checks the disk). On a drive without a Recycle Bin (network, removable) Windows deletes
    /// permanently: <see cref="HasRecycleBin"/> tells the caller beforehand.
    /// </summary>
    public static string? Send(IReadOnlyList<string> fullPaths)
    {
        if (fullPaths.Count == 0)
            return null;
        if (!OperatingSystem.IsWindows())
            return "The Recycle Bin is only available on Windows.";
        return SendWindows(fullPaths);
    }

    /// <summary>True when the path is on a fixed local drive (which has a Recycle Bin).</summary>
    public static bool HasRecycleBin(string fullPath)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(fullPath));
            return !string.IsNullOrEmpty(root) && !root.StartsWith(@"\\", StringComparison.Ordinal) && new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return false; }
    }

    [SupportedOSPlatform("windows")]
    private static string? SendWindows(IReadOnlyList<string> fullPaths)
    {
        var operation = new ShFileOpStruct
        {
            wFunc = FoDelete,
            pFrom = string.Join('\0', fullPaths.Select(Path.GetFullPath)) + "\0\0",
            fFlags = FofAllowUndo | FofNoConfirmation | FofNoErrorUi | FofSilent | FofNoConfirmMkdir,
        };
        var code = SHFileOperation(ref operation);
        if (code != 0)
            return $"the shell could not move them to the Recycle Bin (code 0x{code:X})";
        return operation.fAnyOperationsAborted ? "the shell aborted moving them to the Recycle Bin" : null;
    }

    private const uint FoDelete = 0x0003;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoConfirmMkdir = 0x0200;
    private const ushort FofNoErrorUi = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    [SupportedOSPlatform("windows")]
    private static extern int SHFileOperation(ref ShFileOpStruct fileOp);
}
