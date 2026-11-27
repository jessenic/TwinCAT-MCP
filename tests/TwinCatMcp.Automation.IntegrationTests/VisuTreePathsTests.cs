using TwinCatMcp.Automation;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

public sealed class VisuTreePathsTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "VisuTreePathsTests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void FoldersBelowThePlcProjectBecomeTreeFoldersAndThePlcProjectNameComesFirst()
    {
        var plc = Directory.CreateDirectory(Path.Combine(_dir, "Machine", "PLC1")).FullName;
        File.WriteAllText(Path.Combine(plc, "PLC1.plcproj"), "<Project />");
        var visu = Path.Combine(Directory.CreateDirectory(Path.Combine(plc, "VISUs", "Service")).FullName, "Main.TcVIS");

        var candidates = VisuTreePaths.Candidates(visu, "Main", ["Other", "plc1"]);

        Assert.Equal(["TIPC^PLC1^PLC1 Project^VISUs^Service^Main", "TIPC^Other^Other Project^VISUs^Service^Main"], candidates);
    }

    [Fact]
    public void AFileOutsideAnyPlcProjectHasNoTreePath()
        => Assert.Empty(VisuTreePaths.Candidates(Path.Combine(_dir, "Loose.TcVIS"), "Loose", ["PLC1"]));
}
