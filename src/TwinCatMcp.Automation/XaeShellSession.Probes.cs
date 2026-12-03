namespace TwinCatMcp.Automation;

/// <summary>
/// Hooks for the gated probe tests (GraphicalProbeE2eTests). They run raw DTE and Automation Interface calls in the
/// XAE this session launched, on the STA thread, while watching for modal dialogs. No tool uses them.
/// </summary>
public sealed partial class XaeShellSession
{
    /// <summary>The process id of the XAE this session launched, or null when it attached to one or could not tell.</summary>
    internal int? OwnedXaeProcessId => _ownsDte ? _ownedProcessId : null;

    /// <summary>
    /// Runs <paramref name="work"/> with the DTE and the system manager of the open solution. A modal dialog ends the
    /// wait with an InvalidOperationException that names it; the dialog is never answered. A call the busy IDE
    /// rejects runs again.
    /// </summary>
    internal Task<T> ProbeAsync<T>(Func<dynamic, object, T> work, string what, CancellationToken ct) =>
        RunWatchingDialogsAsync<T>(() =>
        {
            object dte = GetOrCreateDte();
            object sysManager = GetOrCreateSysManager();
            // The probes only read or repeat the same write, so a whole retry is safe when the IDE is busy.
            return RetryIfComBusy(() => work(dte, sysManager));
        }, what, ct);

    /// <summary>Looks up a tree item through the system manager.</summary>
    internal static object ProbeLookup(object sysManager, string treePath) => ComInvoke(sysManager, "LookupTreeItem", treePath)!;

    /// <summary>The implementation or declaration text of a tree item, read with the COM busy retry.</summary>
    internal static string? ProbeRead(object item, bool implementation) => ReadAspect(item, implementation);

    /// <summary>Sets the implementation or declaration text with no save, snapshot or read-back.</summary>
    internal static void ProbeWrite(object item, bool implementation, string text) => WriteAspect(item, implementation, text);

    /// <summary>Calls a member of a COM object through IDispatch (method or property get).</summary>
    internal static object? ProbeInvoke(object target, string member, params object[] arguments) => ComInvoke(target, member, arguments);

    /// <summary>Runs a COM call with the retry for a busy IDE.</summary>
    internal static T ProbeRetry<T>(Func<T> call) => RetryIfComBusy(call);
}
