namespace TwinCatMcp.Hmi.Tests.Catalog;

/// <summary>
/// A private copy of Fixtures/Catalog/FakeSolution in a temp folder. The fixture keeps its packages in
/// "NuGetPackages" because the repository .gitignore drops every Packages/ folder; the copy renames it to the
/// Packages folder NuGet would restore into. Each test gets its own copy because the catalog cache is keyed by
/// project folder and some tests change files.
/// </summary>
internal sealed class CatalogFixture : IDisposable
{
    public CatalogFixture(bool restored = true)
    {
        Root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Hmi.Tests", "Catalog", Guid.NewGuid().ToString("N"));
        var source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Catalog", "FakeSolution");
        Copy(Path.Combine(source, "HMI"), ProjectDirectory);
        // The SDK leaves *.sln and *.*proj out of the copied fixture items, so these two are written here.
        File.WriteAllText(Path.Combine(Root, "FakeHmi.sln"), "");
        File.WriteAllText(Path.Combine(ProjectDirectory, "HMI.hmiproj"), "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\" />");
        if (restored)
            Copy(Path.Combine(source, "NuGetPackages"), Path.Combine(Root, "Packages"));
    }

    public string Root { get; }
    public string ProjectDirectory => Path.Combine(Root, "HMI");

    public string Write(string relativePath, string content)
    {
        var path = Path.Combine(ProjectDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void Copy(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(source))
            Copy(dir, Path.Combine(target, Path.GetFileName(dir)));
    }
}
