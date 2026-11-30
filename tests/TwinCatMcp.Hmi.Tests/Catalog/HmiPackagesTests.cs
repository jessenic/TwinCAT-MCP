using TwinCatMcp.Hmi.Catalog;

namespace TwinCatMcp.Hmi.Tests.Catalog;

public class HmiPackagesTests
{
    [Fact]
    public void ReadsPackagesConfigAndRestoreState()
    {
        using var fixture = new CatalogFixture();
        var set = HmiPackages.Read(fixture.ProjectDirectory);

        Assert.Null(set.Error);
        Assert.Equal(Path.Combine(fixture.Root, "Packages"), set.PackagesFolder);
        Assert.Equal("1.0.0", set.FrameworkVersion);
        Assert.Equal(5, set.Packages.Count);
        Assert.True(set.RestoreNeeded);

        var controls = set.Find("Fake.Controls")!;
        Assert.True(controls.Restored);
        Assert.Equal("native1.12-tchmi", controls.TargetFramework);
        Assert.Equal(Path.Combine(fixture.Root, "Packages", "Fake.Controls.2.0.0", "runtimes", "native1.12-tchmi"), controls.RuntimePath);

        // A server package is restored but has no web runtime folder.
        var server = set.Find(HmiPackages.ServerEngineeringId)!;
        Assert.True(server.Restored);
        Assert.Null(server.RuntimePath);

        var missing = set.Find("Fake.NotRestored")!;
        Assert.False(missing.Restored);
        Assert.Null(missing.Directory);

        var typeScript = set.Find("Microsoft.TypeScript.MSBuild")!;
        Assert.True(typeScript.DevelopmentDependency);
        Assert.Null(typeScript.TargetFramework);
    }

    [Fact]
    public void AcceptsTheHmiprojPath()
    {
        using var fixture = new CatalogFixture();
        var set = HmiPackages.Read(Path.Combine(fixture.ProjectDirectory, "HMI.hmiproj"));
        Assert.Equal(fixture.ProjectDirectory, set.ProjectDirectory);
        Assert.Equal(5, set.Packages.Count);
    }

    [Fact]
    public void UnrestoredPackagesAreReportedNotThrown()
    {
        using var fixture = new CatalogFixture(restored: false);
        var set = HmiPackages.Read(fixture.ProjectDirectory);

        Assert.Equal(5, set.Packages.Count);
        Assert.All(set.Packages, p => Assert.False(p.Restored));
        Assert.True(set.RestoreNeeded);
        // No Packages folder yet: the .sln folder is where a restore will create it.
        Assert.Equal(Path.Combine(fixture.Root, "Packages"), set.PackagesFolder);
    }

    [Fact]
    public void MissingOrBrokenPackagesConfigDoesNotThrow()
    {
        using var fixture = new CatalogFixture();
        var empty = Path.Combine(fixture.Root, "Empty");
        Directory.CreateDirectory(empty);
        var none = HmiPackages.Read(empty);
        Assert.Null(none.PackagesConfigPath);
        Assert.Empty(none.Packages);
        Assert.False(none.RestoreNeeded);

        fixture.Write("packages.config", "<packages><package id=");
        var broken = HmiPackages.Read(fixture.ProjectDirectory);
        Assert.Empty(broken.Packages);
        Assert.NotNull(broken.Error);
    }
}
