namespace TwinCatMcp.Hmi.Catalog;

public sealed partial class HmiControlCatalog
{
    /// <summary>
    /// Drops the cached catalog of a project (its folder or .hmiproj path), so the next <see cref="Load"/> reads the
    /// packages again. The cache already notices changes to packages.config and the restore state; this is for
    /// changes it cannot see, such as a package folder replaced in place by an IDE package update.
    /// </summary>
    /// <returns>True when a cached catalog was dropped.</returns>
    public static bool Invalidate(string projectDirectory)
        => Cache.TryRemove(HmiPackages.NormalizeProjectDirectory(projectDirectory), out _);
}
