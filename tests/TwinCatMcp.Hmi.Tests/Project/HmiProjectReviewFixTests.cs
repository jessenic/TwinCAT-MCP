using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using TwinCatMcp.Hmi.Project;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.Project;

/// <summary>
/// Review findings 25 (path aliases hid the IDE's server), 27 (slow, silently capped project search, hanging UNC
/// paths) and 28 (older Server/Extensions layout read as "nothing configured").
/// </summary>
public class HmiProjectReviewFixTests(ITestOutputHelper output)
{
    // ---- 28: older server config layout ------------------------------------------------------------------------

    [Fact]
    public void ReadsTheOlderServerExtensionsLayout()
    {
        using var mini = new MiniProject();
        MoveToExtensions(mini, "ADS");
        MoveToExtensions(mini, "TcHmiSrv");

        var config = HmiServerConfigReader.Read(mini.HmiDirectory);

        Assert.Empty(config.Issues);
        Assert.Equal(["PLC1", "PLC2"], config.AdsRuntimes.Select(r => r.Name));
        Assert.Contains(config.Extensions, e => e.Name == "ADS");
        Assert.Equal(["Server/Extensions/ADS/ADS.Config.default.json", "Server/Extensions/TcHmiSrv/TcHmiSrv.Config.default.json"], config.ConfigFiles);
        Assert.DoesNotContain("FAKE-SECRET", System.Text.Json.JsonSerializer.Serialize(config), StringComparison.Ordinal);
    }

    [Fact]
    public void TheCurrentLayoutWinsAndAMissingConfigIsAWarning()
    {
        using var mini = new MiniProject();
        Assert.Equal("Server/ADS/ADS.Config.default.json", HmiServerConfigReader.FindExtensionConfig(mini.HmiDirectory, "ADS"));

        mini.Delete(@"Server\ADS\ADS.Config.default.json");
        var config = HmiServerConfigReader.Read(mini.HmiDirectory);

        var issue = Assert.Single(config.Issues);
        Assert.Equal("MISSING_SERVER_CONFIG", issue.Code);
        Assert.Equal(HmiIssueSeverity.Warning, issue.Severity);
        Assert.Contains("Server/Extensions/ADS/ADS.Config.default.json", issue.Message, StringComparison.Ordinal);
    }

    private static void MoveToExtensions(MiniProject mini, string extension)
    {
        var source = Path.Combine(mini.HmiDirectory, "Server", extension);
        var target = Path.Combine(mini.HmiDirectory, "Server", "Extensions", extension);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(source, target);
    }

    // ---- 25: path aliases --------------------------------------------------------------------------------------

    [Fact]
    public void AJunctionAndAShortNameAreTheSameFolder()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(Path.GetTempPath(), "hmi-project-tests", "Path Identity " + Guid.NewGuid().ToString("N")[..8]);
        var project = Path.Combine(root, "A Rather Long Project Folder", "HMI");
        var junction = Path.Combine(root, "Link");
        Directory.CreateDirectory(project);
        try
        {
            if (!CreateJunction(junction, Path.GetDirectoryName(project)!))
                return; // mklink unavailable
            var viaJunction = Path.Combine(junction, "HMI");

            Assert.True(HmiPathIdentity.Same(project, viaJunction));
            Assert.Equal(HmiPathIdentity.Normalize(project), HmiPathIdentity.Normalize(viaJunction), ignoreCase: true);
            // The engineering server match uses the same check: a --storageDir spelled through the junction is this project.
            var target = HmiEngineeringServerLocator.NormalizeDirectory(project);
            Assert.True(HmiEngineeringServerLocator.IsSameDirectory(viaJunction, target, null));

            var buffer = new StringBuilder(1024);
            if (GetShortPathName(project, buffer, buffer.Capacity) > 0 && buffer.ToString().Contains('~'))
                Assert.True(HmiPathIdentity.Same(buffer.ToString(), viaJunction + Path.DirectorySeparatorChar));

            Assert.False(HmiPathIdentity.Same(project, root));
            Assert.False(HmiPathIdentity.Same(project, Path.Combine(root, "does-not-exist")));
        }
        finally
        {
            if (Directory.Exists(junction))
                Directory.Delete(junction); // removes the link only
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AnAdminShareOfTheSameDiskIsTheSameFolder()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var directory = Path.Combine(Path.GetTempPath(), "hmi-project-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var full = Path.GetFullPath(directory);
            var unc = $@"\\localhost\{char.ToLowerInvariant(full[0])}$\{full[3..]}";
            if (!Directory.Exists(unc))
                return; // admin shares are disabled or not accessible here

            Assert.True(HmiPathIdentity.Same(directory, unc));
            Assert.True(HmiPathIdentity.TryGetFileId(directory, out var id));
            Assert.True(HmiEngineeringServerLocator.IsSameDirectory(unc, HmiEngineeringServerLocator.NormalizeDirectory(directory), id));
        }
        finally
        {
            Directory.Delete(directory);
        }
    }

    // ---- 27: project search ------------------------------------------------------------------------------------

    [Fact]
    public void SkipsHiddenDotAndJunctionFolders()
    {
        using var mini = new MiniProject();
        WriteProject(mini.Root, @"Visible\Panel\Panel.hmiproj");
        WriteProject(mini.Root, @".claude\worktrees\copy\HMI\HMI.hmiproj");
        var hidden = WriteProject(mini.Root, @"HiddenFolder\Panel2\Panel2.hmiproj");
        var hiddenDirectory = Path.Combine(mini.Root, "HiddenFolder");
        File.SetAttributes(hiddenDirectory, File.GetAttributes(hiddenDirectory) | FileAttributes.Hidden);
        var junction = Path.Combine(mini.Root, "JunctionToHmi");
        var hasJunction = OperatingSystem.IsWindows() && CreateJunction(junction, mini.HmiDirectory);
        try
        {
            var search = HmiProjectLocator.Search(mini.Root);

            Assert.Equal(["HMI", "Panel"], search.Projects.Select(p => p.Name));
            Assert.False(search.Capped);
            Assert.True(File.Exists(hidden));
            if (hasJunction)
                Assert.DoesNotContain(search.Projects, p => p.HmiprojPath.StartsWith(junction, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            File.SetAttributes(hiddenDirectory, FileAttributes.Directory);
            if (hasJunction)
                Directory.Delete(junction);
        }
    }

    [Fact]
    public void ASearchCutShortSaysSo()
    {
        using var mini = new MiniProject();

        var capped = HmiProjectLocator.Search(mini.Root, TimeSpan.Zero);
        Assert.True(capped.Capped);
        Assert.NotNull(capped.CapReason);

        var full = HmiProjectLocator.Search(mini.Root);
        Assert.False(full.Capped);
        Assert.Null(full.CapReason);
        Assert.True(full.DirectoriesVisited > 0);
        // A .sln or .hmiproj is not a walk and is never capped.
        Assert.False(HmiProjectLocator.Search(mini.SolutionPath, TimeSpan.Zero).Capped);
    }

    [Fact]
    public void AnEmptySearchThatHitTheDepthLimitSaysSo()
    {
        using var mini = new MiniProject();
        var root = Path.Combine(mini.Root, "deep");
        // Four folder levels below the root is searched; five is not.
        WriteProject(root, Path.Combine("a", "b", "c", "d", "Four.hmiproj"));
        var found = HmiProjectLocator.Search(root);
        Assert.Equal(["Four"], found.Projects.Select(p => p.Name));
        Assert.False(found.Capped);

        var deeper = Path.Combine(mini.Root, "deeper");
        WriteProject(deeper, Path.Combine("a", "b", "c", "d", "e", "Five.hmiproj"));
        var missed = HmiProjectLocator.Search(deeper);
        Assert.Empty(missed.Projects);
        Assert.True(missed.Capped);
        Assert.Contains("deeper folders were not searched", missed.CapReason);

        // Nothing below the limit: an empty result is a real miss.
        var shallow = Path.Combine(mini.Root, "shallow");
        Directory.CreateDirectory(Path.Combine(shallow, "a", "b"));
        var none = HmiProjectLocator.Search(shallow);
        Assert.Empty(none.Projects);
        Assert.False(none.Capped);
    }

    [Fact]
    public void AnUnreachableUncPathFailsFast()
    {
        if (!OperatingSystem.IsWindows())
            return;
        // 192.0.2.1 is TEST-NET-1 (RFC 5737), never routed: Directory.Exists on it waits ~40 s for the SMB connect.
        var watch = Stopwatch.StartNew();
        var error = Assert.ThrowsAny<IOException>(() => HmiProjectLocator.Find(@"\\192.0.2.1\share\HMI"));
        watch.Stop();
        output.WriteLine($"{error.GetType().Name} after {watch.ElapsedMilliseconds} ms: {error.Message}");

        Assert.True(watch.Elapsed < HmiProjectLocator.NetworkProbeTimeout + TimeSpan.FromSeconds(1.5), $"took {watch.ElapsedMilliseconds} ms");
    }

    [Theory]
    [InlineData(@"C:\Projects\ExampleHmi\HMI", true)]
    [InlineData(@"..\HMI", true)]
    [InlineData("HMI/Pages", true)]
    [InlineData(@"\\server\share\HMI", true)]
    [InlineData("ExampleHmi.sln", true)]
    [InlineData("HMI.hmiproj", true)]
    [InlineData(".", true)]
    [InlineData("..", true)]
    [InlineData("HMI", false)]
    [InlineData("Panel", false)]
    public void TellsAPathFromAProjectName(string value, bool isPath)
        => Assert.Equal(isPath, HmiProjectLocator.LooksLikePath(value));

    [Fact]
    public void RecognisesNetworkPaths()
    {
        Assert.True(HmiProjectLocator.IsNetworkPath(@"\\server\share\HMI"));
        Assert.False(HmiProjectLocator.IsNetworkPath(Path.GetTempPath()));
    }

    /// <summary>
    /// Every project under the TWINCAT_MCP_HMI_CORPUS folder is found (the TWINCAT_HMI_CORPUS project too when it is
    /// inside), and large folders stay within the budget.
    /// </summary>
    [Markup.HmiCorpusFact]
    public void RealCorpusSearchIsCompleteAndBounded()
    {
        var corpusRoot = Markup.HmiCorpusFactAttribute.Root!;
        var watch = Stopwatch.StartNew();
        var proj = HmiProjectLocator.Search(corpusRoot);
        output.WriteLine($"Corpus root: {proj.Projects.Count} projects, {proj.DirectoriesVisited} folders, capped={proj.Capped} ({proj.CapReason}), {watch.ElapsedMilliseconds} ms");
        Assert.False(proj.Capped);
        Assert.NotEmpty(proj.Projects);
        foreach (var known in HmiCorpus.Folders(HmiCorpus.Project14Variable)
                     .Where(f => f.StartsWith(Path.GetFullPath(corpusRoot).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
            Assert.Contains(proj.Projects, p => p.HmiprojPath.Equals(HmiCorpus.Hmiproj(known), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(proj.Projects, p => p.HmiprojPath.Contains(@"\.claude\", StringComparison.OrdinalIgnoreCase));

        foreach (var large in new[] { @"C:\", @"C:\Windows", @"C:\Program Files" })
        {
            watch.Restart();
            var search = HmiProjectLocator.Search(large);
            output.WriteLine($"{large}: {search.Projects.Count} projects, {search.DirectoriesVisited} folders, capped={search.Capped} ({search.CapReason}), {watch.ElapsedMilliseconds} ms");
            Assert.True(watch.Elapsed < HmiProjectLocator.DefaultSearchBudget + TimeSpan.FromSeconds(2), $"{large} took {watch.ElapsedMilliseconds} ms");
        }
    }

    /// <summary>The corpus project open in XAE: the IDE's server is found through \\localhost\x$ and a junction too.</summary>
    [HmiCorpusFact]
    public void RealProjectServerIsFoundThroughAliases()
    {
        var hmi = HmiCorpus.Project14;
        var direct = HmiEngineeringServerLocator.Find(hmi).Where(s => !s.Stale).ToList();
        if (direct.Count == 0)
            return; // no XAE has the corpus project open
        var unc = $@"\\localhost\{hmi[0]}$\{hmi[3..]}";
        if (Directory.Exists(unc))
        {
            var viaUnc = HmiEngineeringServerLocator.Find(unc).Where(s => !s.Stale).ToList();
            output.WriteLine($"UNC: {viaUnc.Count} live servers (direct {direct.Count})");
            Assert.Equal(direct.Select(s => s.ProcessId), viaUnc.Select(s => s.ProcessId));
        }

        var root = Path.Combine(Path.GetTempPath(), "hmi-project-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var junction = Path.Combine(root, "Link");
        try
        {
            if (!CreateJunction(junction, Path.GetDirectoryName(hmi)!))
                return;
            var viaJunction = HmiEngineeringServerLocator.Find(Path.Combine(junction, Path.GetFileName(hmi))).Where(s => !s.Stale).ToList();
            output.WriteLine($"Junction: {viaJunction.Count} live servers");
            Assert.Equal(direct.Select(s => s.ProcessId), viaJunction.Select(s => s.ProcessId));
        }
        finally
        {
            if (Directory.Exists(junction))
                Directory.Delete(junction);
            Directory.Delete(root, recursive: true);
        }
    }

    private static string WriteProject(string root, string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "<Project />");
        return path;
    }

    /// <summary>A directory junction (no privilege needed, unlike a symlink).</summary>
    internal static bool CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (process is null)
            return false;
        process.WaitForExit(10000);
        return process.HasExited && process.ExitCode == 0 && Directory.Exists(link);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetShortPathName(string longPath, StringBuilder shortPath, int bufferLength);
}
