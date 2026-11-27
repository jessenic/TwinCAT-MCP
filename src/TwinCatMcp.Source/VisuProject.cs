using System.Globalization;
using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>
/// What a visualization needs from its PLC project to be drawn: the image pools (an image is referenced as
/// "Pool.BitmapID" or "BitmapID", and the pool names a file relative to the PLC project) and the display size
/// set in the visualization manager.
/// </summary>
public sealed class VisuProject
{
    private readonly Dictionary<string, string> _images = new(StringComparer.OrdinalIgnoreCase);

    private VisuProject(string? projectDirectory) => ProjectDirectory = projectDirectory;

    /// <summary>The folder of the .plcproj the visualization belongs to, or null.</summary>
    public string? ProjectDirectory { get; }

    /// <summary>The display size from the visualization manager (the first client with a specified size), or null.</summary>
    public (int Width, int Height)? ClientSize { get; private set; }

    public static VisuProject For(string visuPath)
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(visuPath))!);
        while (dir is not null && !dir.EnumerateFiles("*.plcproj").Any())
            dir = dir.Parent;
        var project = new VisuProject(dir?.FullName);
        if (dir is null)
            return project;

        foreach (var pool in dir.EnumerateFiles("*.TcIPO", SearchOption.AllDirectories))
            project.ReadImagePool(pool.FullName);
        foreach (var manager in dir.EnumerateFiles("*.TcVMO", SearchOption.AllDirectories))
        {
            project.ClientSize ??= ReadClientSize(manager.FullName);
            if (project.ClientSize is not null)
                break;
        }
        return project;
    }

    /// <summary>The file of an image pool entry ("ImagePool.Logo" or "Logo"), or null when it isn't a project image.</summary>
    public string? ResolveImage(string imageId)
        => _images.GetValueOrDefault(imageId.Trim().Trim('"'));

    private void ReadImagePool(string path)
    {
        try
        {
            var root = XDocument.Load(path).Root?.Element("ImagePool");
            var poolName = (string?)root?.Attribute("Name") ?? Path.GetFileNameWithoutExtension(path);
            foreach (var item in root?.Descendants("o") ?? [])
            {
                string? Value(string n) => item.Elements("v").FirstOrDefault(v => (string?)v.Attribute("n") == n)?.Value.Trim('"');
                if (Value("BitmapID") is not { Length: > 0 } id || Value("FileID") is not { Length: > 0 } fileId)
                    continue;
                // FileID is "<guid>|relative\path.png"; the path is relative to the PLC project folder.
                var relative = fileId.Contains('|') ? fileId[(fileId.IndexOf('|') + 1)..] : fileId;
                var file = Path.IsPathRooted(relative) ? relative : Path.Combine(ProjectDirectory!, relative);
                if (!File.Exists(file))
                    continue;
                _images[$"{poolName}.{id}"] = file;
                _images.TryAdd(id, file);
            }
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException) { }
    }

    private static (int, int)? ReadClientSize(string path)
    {
        try
        {
            // Each client (target visu, web visu) holds ClientSizeMode, ClientSizeX and ClientSizeY in one object.
            foreach (var o in XDocument.Load(path).Descendants("o"))
            {
                string? Value(string n) => o.Elements("v").FirstOrDefault(v => (string?)v.Attribute("n") == n)?.Value;
                if (Value("ClientSizeMode") == "Specified"
                    && int.TryParse(Value("ClientSizeX"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w)
                    && int.TryParse(Value("ClientSizeY"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
                    && w > 0 && h > 0)
                    return (w, h);
            }
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException) { }
        return null;
    }
}
