using TwinCatMcp.Hmi.Authoring;

namespace TwinCatMcp.Hmi.Files;

/// <summary>
/// The editor host of Files mode: no IDE has the project, so there are no designer tabs to save, close or reopen.
/// Registered with <see cref="HmiWriteCoordinator"/> only when the caller asked for Files mode explicitly and no IDE
/// or engineering server holds the project (see <see cref="HmiFilesModeGuard"/>).
/// </summary>
public sealed class HmiFilesEditorHost : IHmiEditorHost
{
    public static readonly HmiFilesEditorHost Instance = new();

    public Task<HmiTabState?> CloseIfOpenAsync(string fullPath, CancellationToken ct) => Task.FromResult<HmiTabState?>(null);

    public Task ReopenAsync(string fullPath, CancellationToken ct) => Task.CompletedTask;
}
