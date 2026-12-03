using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>
/// The TwinCAT build a write goes to. Some FBD/LD shapes build on 3.1.4026 and not on 3.1.4024
/// (docs/GRAPHICAL_PROBES.md, section 14). The build is a number (4026 of "3.1.4026.27"); null means unknown, and a
/// rule that depends on the build then takes the safe side.
/// </summary>
public static class TwinCatBuilds
{
    /// <summary>The build number of a TwinCAT version ("3.1.4026.27" gives 4026), or null.</summary>
    public static int? Parse(string? version) => PlcOpenConflictModes.ParseBuild(version);

    /// <summary>True only when the build is known and is 3.1.4026 or later.</summary>
    public static bool Is4026OrLater(int? build) => build is >= 4026;

    /// <summary>"3.1.4024" or "unknown", for messages.</summary>
    public static string Describe(int? build) => build is { } b ? $"3.1.{b}" : "unknown";

    /// <summary>
    /// The build a TwinCAT project pins with TcVersionFixed="true", for a PLC file inside it: the first .tsproj found in
    /// the file's folder or a folder above it (up to five levels). Null when there is none, when it is not pinned, or
    /// when it cannot be read. An unpinned project opens with whatever build XAE uses, so its TcVersion says nothing.
    /// </summary>
    public static int? PinnedBuildFor(string plcFile)
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(plcFile));
            for (var level = 0; folder is not null && level <= 5; level++, folder = Path.GetDirectoryName(folder))
            {
                var projects = Directory.GetFiles(folder, "*.tsproj");
                if (projects.Length == 0)
                    continue;
                var builds = projects.Select(p => XDocument.Load(p).Root)
                    .Select(r => string.Equals((string?)r?.Attribute("TcVersionFixed"), "true", StringComparison.OrdinalIgnoreCase) ? Parse((string?)r?.Attribute("TcVersion")) : null)
                    .Distinct().ToList();
                return builds.Count == 1 ? builds[0] : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or ArgumentException)
        {
        }
        return null;
    }
}
