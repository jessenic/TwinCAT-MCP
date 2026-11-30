using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Tests.Project;

public class HmiProjectLocatorTests
{
    [Fact]
    public void FindsProjectFromSolution()
    {
        using var mini = new MiniProject();

        var project = Assert.Single(HmiProjectLocator.Find(mini.SolutionPath));

        Assert.Equal(new HmiProjectRef("HMI", mini.HmiprojPath, mini.HmiDirectory, mini.SolutionPath), project);
    }

    [Fact]
    public void FindsSolutionFromProjectFileAndFolder()
    {
        using var mini = new MiniProject();
        var expected = new HmiProjectRef("HMI", mini.HmiprojPath, mini.HmiDirectory, mini.SolutionPath);

        Assert.Equal(expected, Assert.Single(HmiProjectLocator.Find(mini.HmiprojPath)));
        Assert.Equal(expected, Assert.Single(HmiProjectLocator.Find(mini.HmiDirectory)));
        Assert.Equal(expected, Assert.Single(HmiProjectLocator.Find(mini.Root)));
    }

    [Fact]
    public void SkipsIgnoredFoldersAndHandlesProjectsWithoutSolution()
    {
        using var mini = new MiniProject();
        mini.Write(@"backup_2024-01-01T00_00_00.0000000Z.Server\Copy.hmiproj", "<Project />");
        mini.Write(@"bin\Copy.hmiproj", "<Project />");
        var other = Path.Combine(mini.Root, "Other", "Panel");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "Panel.hmiproj"), "<Project />");

        var found = HmiProjectLocator.Find(mini.Root);

        Assert.Equal(["HMI", "Panel"], found.Select(p => p.Name));
        Assert.Null(found[1].SolutionPath);
    }

    [Fact]
    public void MissingPathThrows()
        => Assert.Throws<FileNotFoundException>(() => HmiProjectLocator.Find(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));

    [Fact]
    public void SolutionWithoutHmiProjectFindsNothing()
    {
        using var mini = new MiniProject();
        var solution = Path.Combine(mini.Root, "Plc.sln");
        File.WriteAllText(solution, "Project(\"{B1E792BE-AA5F-4E3C-8C82-674BF9C0715B}\") = \"Mini\", \"Mini\\Mini.tsproj\", \"{1}\"\r\nEndProject\r\n");

        Assert.Empty(HmiProjectLocator.Find(solution));
    }

    [Fact]
    public void PrefersTheSolutionThatListsTheHmiOverASiblingPlcSolution()
    {
        // A repository with the PLC in ExamplePlc.sln and the HMI in its own solution; the PLC one sorts first by name.
        using var mini = new MiniProject();
        var plcSolution = Path.Combine(mini.Root, "ExamplePlc.sln");
        File.WriteAllText(plcSolution, "Project(\"{B1E792BE-AA5F-4E3C-8C82-674BF9C0715B}\") = \"ExamplePlc\", \"ExamplePlc\\ExamplePlc.tsproj\", \"{1}\"\r\nEndProject\r\n");

        var fromRepo = Assert.Single(HmiProjectLocator.Find(mini.Root));
        Assert.Equal(mini.HmiprojPath, fromRepo.HmiprojPath);
        Assert.Equal(mini.SolutionPath, fromRepo.SolutionPath);

        Assert.Equal(mini.HmiprojPath, Assert.Single(HmiProjectLocator.Find(mini.SolutionPath)).HmiprojPath);
        Assert.Empty(HmiProjectLocator.Find(plcSolution));
    }
}
