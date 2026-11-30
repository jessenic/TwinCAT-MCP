using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Files;

/// <summary>
/// When Files mode may write a project. Files mode is entered only on request (<c>ideMode:'files'</c> on a mutating
/// tool, or a <c>scratch:&lt;id&gt;</c> project) and never while an IDE or an engineering server holds the project:
/// an XAE keeps its own copy of the registries and would write it back over ours on its next save, and the designer
/// would raise its blocking reload prompt for a page written under it.
/// </summary>
public static class HmiFilesModeGuard
{
    /// <summary>The ideMode value that selects Files mode.</summary>
    public const string Files = "files";

    /// <summary>True for ideMode 'files'; false for null, '', 'ide' or 'auto'.</summary>
    /// <exception cref="ArgumentException">Any other value.</exception>
    public static bool Requested(string? ideMode) => ideMode?.Trim().ToLowerInvariant() switch
    {
        null or "" or "ide" or "auto" => false,
        Files => true,
        _ => throw new ArgumentException("ideMode must be 'files' (write without an IDE) or omitted (write through the attached XAE)."),
    };

    /// <summary>
    /// True when a server holds its folder: it listens (an orphaned server whose XAE has ended keeps serving, and may
    /// still be wired to a PLC), or the XAE that started it is still running. Only a leftover that neither listens nor
    /// has a live XAE parent is ignored.
    /// </summary>
    public static bool HoldsProject(HmiEngineeringServer server) => server.Listening || (server.ParentAlive && server.ParentIsXae);

    /// <summary>
    /// Why the project cannot be written in Files mode because something holds it, or null when nothing does. A live
    /// engineering server for the folder (any parent), or one whose XAE is still running, holds it; the scratch
    /// server this MCP started for a scratch copy (<paramref name="ownScratchServerProcessId"/>) does not, because it
    /// only serves the files.
    /// </summary>
    public static string? Refusal(string projectName, IEnumerable<HmiEngineeringServer> servers, int? ownScratchServerProcessId)
    {
        foreach (var server in servers)
        {
            if (ownScratchServerProcessId is { } own && server.ProcessId == own)
                continue;
            if (HoldsProject(server))
            {
                var owner = server.ParentIsXae
                    ? $"the XAE process {server.ParentProcessId}"
                    : server.ParentName is { } parentName ? $"{parentName} (process {server.ParentProcessId})" : "a process that has exited";
                return $"{projectName} is held by an engineering server (TcHmiSrv process {server.ProcessId}, started by {owner}). Files mode " +
                       "never writes a project an IDE or server holds: the IDE would write its own registries back over the change. " +
                       (server.ParentIsXae
                           ? $"Attach to that XAE (attach_xae_shell) and edit in Ide mode, or ask the user to close the project in XAE {server.ParentProcessId} first."
                           : "Ask the user what that server is before stopping anything; this MCP never stops processes it did not start.");
            }
        }
        return null;
    }
}
