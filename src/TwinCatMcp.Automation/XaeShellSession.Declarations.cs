namespace TwinCatMcp.Automation;

public sealed partial class XaeShellSession
{
    /// <summary>
    /// The declaration text of a PLC object, or null when the item has none or cannot be looked up. Only reads:
    /// unlike <see cref="ReadPlcObjectCodeAsync"/> it does not count as the read that unblocks an object after a
    /// failed rollback.
    /// </summary>
    public async Task<string?> ReadPlcDeclarationAsync(string treePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await RunAsync(() =>
        {
            try
            {
                var item = ComInvoke(GetOrCreateSysManager(), "LookupTreeItem", treePath)!;
                return item is ITcPlcDeclaration declaration ? RetryIfComBusy(() => declaration.DeclarationText) : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        });
    }
}
