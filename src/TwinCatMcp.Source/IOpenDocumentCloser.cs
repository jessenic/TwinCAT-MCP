namespace TwinCatMcp.Source;

/// <summary>
/// Closes a file's editor tab in an attached XAE Shell before a tool writes the file on disk. The IDE only offers
/// to reload a changed file that is open in a tab; an open tab would otherwise keep the old text and write it back
/// on the next save. Implemented by the XAE session; a no-op when no IDE is attached.
/// </summary>
public interface IOpenDocumentCloser
{
    /// <summary>
    /// Closes the file's tab if it is open, saving unsaved edits first so the write applies on top of them.
    /// Returns what was done, or null when the file wasn't open (or no IDE is attached).
    /// </summary>
    Task<string?> CloseIfOpenAsync(string path, CancellationToken ct);
}
