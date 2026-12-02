using TwinCatMcp.Source;

namespace TwinCatMcp.Automation;

/// <summary>What a later check found for an object this session wrote.</summary>
/// <param name="Aspect">"implementation" or "declaration".</param>
/// <param name="Where">"IDE" or "disk".</param>
/// <param name="State">"empty", "different", "missing" (the object or its element no longer exists) or "not saved".</param>
/// <param name="Loud">True for the cases that must not pass as a warning: text that was written is gone or did not reach the file.</param>
public sealed record WrittenObjectFinding(string TreePath, string Aspect, string Where, string State, bool Loud, string Message);

/// <summary>
/// Remembers the code this session wrote through the Automation Interface (tree path, aspect, fingerprint) so
/// save and build can report an object whose body is empty now or no longer equals what was last written. The
/// reported loss was silent because nothing compared an object with what had been written into it after other
/// writes, a build and a save had run.
///
/// Pure bookkeeping: the texts are read through delegates, so it is tested with fakes. Not thread-safe; the
/// session uses it on its STA thread only.
/// </summary>
internal sealed class WrittenObjectTracker
{
    /// <param name="File">The object's file on disk and the element names leading to it, when known.</param>
    internal sealed record Entry(string TreePath, bool Implementation, string Fingerprint, int Length, bool Empty, string? File, IReadOnlyList<string>? Names)
    {
        public string Aspect => Implementation ? "implementation" : "declaration";
    }

    private readonly Dictionary<(string Path, bool Implementation), Entry> _entries = new(KeyComparer.Instance);

    public int Count => _entries.Count;

    public IReadOnlyCollection<Entry> Entries => _entries.Values;

    /// <summary>Records text that was written and verified in the IDE.</summary>
    public void Record(string treePath, bool implementation, string text, string? file, IReadOnlyList<string>? names)
        => _entries[(treePath, implementation)] = new Entry(treePath, implementation, PlcCodeComparison.Fingerprint(text), text.Length,
            string.IsNullOrWhiteSpace(text), file, names);

    /// <summary>Forgets an object and everything below it (it was deleted).</summary>
    public void Forget(string treePath)
    {
        foreach (var key in _entries.Keys.Where(k => k.Path.Equals(treePath, StringComparison.OrdinalIgnoreCase) ||
                                                     k.Path.StartsWith(treePath + "^", StringComparison.OrdinalIgnoreCase)).ToList())
            _entries.Remove(key);
    }

    public void Clear() => _entries.Clear();

    /// <summary>
    /// Compares every recorded object with what the IDE holds now and, when <paramref name="readDisk"/> is given
    /// (after a save), with its file.
    /// - IDE text gone (empty where text was written): loud, and the object stays recorded until it has text again.
    /// - IDE text different: a warning, once; the new text becomes the reference (somebody edited the object).
    /// - Object no longer there: a warning, once.
    /// - After a save the file does not hold the IDE's text: loud.
    /// </summary>
    /// <param name="readIde">Current text of an entry in the IDE, or null when the object no longer resolves.</param>
    /// <param name="readDisk">Current text of an entry in its file, or null when file or element is missing.</param>
    public IReadOnlyList<WrittenObjectFinding> Check(Func<Entry, string?> readIde, Func<Entry, string?>? readDisk)
    {
        var findings = new List<WrittenObjectFinding>();
        foreach (var entry in _entries.Values.ToList())
        {
            var key = (entry.TreePath, entry.Implementation);
            var ide = readIde(entry);
            if (ide is null)
            {
                findings.Add(new(entry.TreePath, entry.Aspect, "IDE", "missing", false,
                    $"{entry.TreePath}: the object this session wrote ({entry.Aspect}, {entry.Length} characters) no longer exists in the project tree."));
                _entries.Remove(key);
                continue;
            }

            var current = entry;
            if (PlcCodeComparison.Fingerprint(ide) != entry.Fingerprint)
            {
                if (string.IsNullOrWhiteSpace(ide) && !entry.Empty)
                {
                    findings.Add(new(entry.TreePath, entry.Aspect, "IDE", "empty", true,
                        $"{entry.TreePath}: the {entry.Aspect} is EMPTY in the IDE, but this session wrote {entry.Length} characters into it. " +
                        "The text was lost after the write; write it again and check the result."));
                    continue; // nothing on disk can be right either; keep the entry
                }

                findings.Add(new(entry.TreePath, entry.Aspect, "IDE", "different", false,
                    $"{entry.TreePath}: the {entry.Aspect} in the IDE ({ide.Length} characters) is no longer the text this session last wrote ({entry.Length} characters). " +
                    "If nobody edited it in XAE, read it and check."));
                current = entry with { Fingerprint = PlcCodeComparison.Fingerprint(ide), Length = ide.Length, Empty = string.IsNullOrWhiteSpace(ide) };
                _entries[key] = current;
            }

            if (readDisk is null || current.File is null)
                continue;
            var disk = readDisk(current);
            if (disk is null)
            {
                findings.Add(new(entry.TreePath, entry.Aspect, "disk", "missing", !current.Empty,
                    $"{entry.TreePath}: not found in '{current.File}' after the save, while the IDE holds {current.Length} characters of {entry.Aspect}."));
            }
            else if (PlcCodeComparison.Fingerprint(disk) != current.Fingerprint)
            {
                var empty = string.IsNullOrWhiteSpace(disk);
                findings.Add(new(entry.TreePath, entry.Aspect, "disk", empty ? "empty" : "not saved", true,
                    $"{entry.TreePath}: the {entry.Aspect} in '{current.File}' is {(empty ? "EMPTY" : $"different ({disk.Length} characters)")} after the save, " +
                    $"while the IDE holds {current.Length} characters. The file does not contain what the IDE shows; do not commit or download it."));
            }
        }
        return findings;
    }

    private sealed class KeyComparer : IEqualityComparer<(string Path, bool Implementation)>
    {
        public static readonly KeyComparer Instance = new();
        public bool Equals((string Path, bool Implementation) x, (string Path, bool Implementation) y)
            => x.Implementation == y.Implementation && string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Path, bool Implementation) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path), obj.Implementation);
    }
}
