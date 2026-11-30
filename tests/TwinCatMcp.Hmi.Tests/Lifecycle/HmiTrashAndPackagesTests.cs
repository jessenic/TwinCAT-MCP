using System.Text.Json;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Lifecycle;
using TwinCatMcp.Hmi.Tests.Project;

namespace TwinCatMcp.Hmi.Tests.Lifecycle;

public sealed class HmiTrashTests : IDisposable
{
    private readonly MiniProject _mini = new();
    private readonly string _trash = Path.Combine(Path.GetTempPath(), "hmi-trash-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _mini.Dispose();
        try { Directory.Delete(_trash, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Backup_keeps_the_layout_and_writes_a_manifest_with_hashes()
    {
        var now = new DateTime(2026, 1, 2, 3, 4, 5, 678);
        var entry = HmiTrash.Backup(_mini.HmiDirectory, "HMI", "delete",
            ["Controls/Motor.usercontrol", "Controls\\Motor.usercontrol.json", "Controls/Gone.usercontrol"], _trash, now);
        Assert.Equal(Path.Combine(_trash, "20260102-030405-678_HMI_delete"), entry.Folder);
        Assert.Equal(["Controls/Motor.usercontrol", "Controls/Motor.usercontrol.json"], entry.Files.Select(f => f.Url));
        foreach (var file in entry.Files)
        {
            Assert.Equal(File.ReadAllBytes(Path.Combine(_mini.HmiDirectory, file.Url)), File.ReadAllBytes(file.BackupPath));
            Assert.Equal(64, file.Sha256.Length);
        }
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(entry.Folder, "manifest.json")));
        Assert.Equal("delete", manifest.RootElement.GetProperty("Operation").GetString());
        Assert.Equal(2, manifest.RootElement.GetProperty("Files").GetArrayLength());

        // A second backup in the same millisecond gets its own folder.
        var again = HmiTrash.Backup(_mini.HmiDirectory, "HMI", "delete", ["Controls/Motor.usercontrol"], _trash, now);
        Assert.Equal(entry.Folder + "-2", again.Folder);
    }
}

public sealed class HmiPackageInventoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hmi-package-tests", Guid.NewGuid().ToString("N"));

    public HmiPackageInventoryTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "HMI"));
        File.WriteAllText(Path.Combine(_root, "App.sln"), "");
        File.WriteAllText(Path.Combine(_root, "HMI", "packages.config"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<packages>\r\n" +
            "  <package id=\"Beckhoff.TwinCAT.HMI.Framework\" version=\"14.4.5\" targetFramework=\"native1.12-tchmi\" />\r\n" +
            "  <package id=\"Beckhoff.TwinCAT.HMI.Controls\" version=\"14.5.1\" targetFramework=\"native1.12-tchmi\" />\r\n" +
            "  <package id=\"Beckhoff.TwinCAT.HMI.PDFViewer\" version=\"14.4.1\" targetFramework=\"native1.12-tchmi\" />\r\n" +
            "  <package id=\"Beckhoff.TwinCAT.HMI.Server.Engineering\" version=\"22.0.7983\" targetFramework=\"native1.12-tchmi\" />\r\n" +
            "</packages>\r\n");
        Directory.CreateDirectory(Path.Combine(_root, "Packages", "Beckhoff.TwinCAT.HMI.Framework.14.4.5"));
        Directory.CreateDirectory(Path.Combine(_root, "Packages", "Beckhoff.TwinCAT.HMI.PDFViewer.14.4.1"));
        Directory.CreateDirectory(Path.Combine(_root, "Packages", "Beckhoff.TwinCAT.HMI.PDFViewer.14.3.344"));
        var feed = Path.Combine(_root, "feed");
        Directory.CreateDirectory(feed);
        foreach (var name in new[] { "Beckhoff.TwinCAT.HMI.PDFViewer.14.6.4.nupkg", "Beckhoff.TwinCAT.HMI.PDFViewer.14.10.1.nupkg", "Beckhoff.TwinCAT.HMI.PDFViewer.Extra.1.0.0.nupkg" })
            File.WriteAllText(Path.Combine(feed, name), "");
        Directory.CreateDirectory(Path.Combine(_root, "cache", "beckhoff.twincat.hmi.controls", "14.9.11"));
        File.WriteAllText(Path.Combine(_root, "user.config"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<configuration>\r\n  <packageSources>\r\n" +
            "    <add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" protocolVersion=\"3\" />\r\n" +
            "    <add key=\"Offline\" value=\"" + feed + "\" />\r\n" +
            "    <add key=\"Gone\" value=\"" + Path.Combine(_root, "missing") + "\" />\r\n" +
            "  </packageSources>\r\n" +
            "  <disabledPackageSources>\r\n    <add key=\"Gone\" value=\"true\" />\r\n  </disabledPackageSources>\r\n" +
            "  <packageSourceCredentials>\r\n    <Offline>\r\n      <add key=\"ClearTextPassword\" value=\"FAKE-SECRET\" />\r\n    </Offline>\r\n  </packageSourceCredentials>\r\n" +
            "</configuration>\r\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private HmiPackageInventoryReport Read() => HmiPackageInventory.Read(Path.Combine(_root, "HMI"), [Path.Combine(_root, "user.config")], Path.Combine(_root, "cache"));

    [Fact]
    public void Lists_offline_versions_from_feeds_the_packages_folder_and_the_cache()
    {
        var report = Read();
        var pdf = report.Packages.Single(p => p.Id == "Beckhoff.TwinCAT.HMI.PDFViewer");
        Assert.True(pdf.Restored);
        Assert.Equal(["14.10.1", "14.6.4", "14.4.1", "14.3.344"], pdf.LocalVersions);
        Assert.Equal("14.10.1", pdf.NewerLocal);
        var controls = report.Packages.Single(p => p.Id == "Beckhoff.TwinCAT.HMI.Controls");
        Assert.False(controls.Restored);
        Assert.Equal(["14.9.11"], controls.LocalVersions);
        Assert.True(report.RestoreNeeded);
    }

    [Fact]
    public void Sources_are_read_without_credentials_and_with_their_state()
    {
        var report = Read();
        Assert.Equal(["nuget.org", "Offline", "Gone"], report.Sources.Select(s => s.Name));
        Assert.False(report.Sources[0].IsLocal);
        Assert.True(report.Sources[1].IsLocal && report.Sources[1].Exists && report.Sources[1].Enabled);
        Assert.False(report.Sources[2].Enabled);
        Assert.DoesNotContain("FAKE-SECRET", JsonSerializer.Serialize(report));
    }

    [Fact]
    public void A_project_level_clear_hides_the_user_sources()
    {
        File.WriteAllText(Path.Combine(_root, "NuGet.Config"),
            "<configuration><packageSources><clear /><add key=\"Local\" value=\"feed\" /></packageSources></configuration>");
        var sources = HmiPackageInventory.ReadSources(Path.Combine(_root, "HMI"), [Path.Combine(_root, "user.config")]);
        var local = Assert.Single(sources);
        Assert.Equal(Path.Combine(_root, "feed"), local.Source);
        Assert.True(local.Exists);
    }

    [Fact]
    public void Skew_names_packages_of_one_release_line_at_different_versions()
    {
        var skew = Read().Skew;
        Assert.Contains(skew, s => s.StartsWith("14.x packages are pinned at different versions", StringComparison.Ordinal));
        Assert.Contains(skew, s => s.StartsWith("Controls 14.5.1 is newer than the Framework 14.4.5", StringComparison.Ordinal));
        Assert.DoesNotContain(skew, s => s.StartsWith("22.x", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("14.10.1", "14.9.11", 1)]
    [InlineData("14.4.1", "14.4.1", 0)]
    [InlineData("1.0.0-beta", "1.0.0", -1)]
    [InlineData("22.0.7983", "22.0.7983.0", 0)]
    public void Versions_compare_numerically(string a, string b, int sign) => Assert.Equal(sign, Math.Sign(HmiPackageInventory.Compare(a, b)));

    [Fact]
    public void Version_after_an_id_does_not_take_a_longer_id()
    {
        Assert.Equal("14.4.1", HmiPackageInventory.VersionAfter("Beckhoff.TwinCAT.HMI.PDFViewer.14.4.1", "Beckhoff.TwinCAT.HMI.PDFViewer"));
        Assert.Null(HmiPackageInventory.VersionAfter("Beckhoff.TwinCAT.HMI.PDFViewer.Extra.1.0.0", "Beckhoff.TwinCAT.HMI.PDFViewer"));
    }

    [Fact]
    public void The_catalog_cache_can_be_dropped()
    {
        var hmi = Path.Combine(_root, "HMI");
        _ = HmiControlCatalog.Load(hmi);
        Assert.True(HmiControlCatalog.Invalidate(hmi));
        Assert.False(HmiControlCatalog.Invalidate(hmi));
    }
}
