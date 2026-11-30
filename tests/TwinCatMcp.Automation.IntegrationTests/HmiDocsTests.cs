using System.Reflection;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using TwinCatMcp.Automation.Hmi;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// docs/AUTOMATION.md has one table of every TwinCAT HMI tool. It must list each [McpServerTool] of the HMI tool
/// classes exactly once and nothing else, and no doc may name an HMI tool that does not exist.
/// </summary>
public class HmiDocsTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "TwinCatMcp.slnx")))
                return dir.FullName;
        throw new InvalidOperationException("TwinCatMcp.slnx not found above the test output folder.");
    }

    private static SortedSet<string> HmiToolNames() => new(
        typeof(HmiTools).Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(HmiTools).Namespace)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .OfType<string>(),
        StringComparer.Ordinal);

    [Fact]
    public void AutomationDocToolTableListsEveryHmiTool()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot, "docs", "AUTOMATION.md"));
        var start = text.IndexOf("#### Tools", StringComparison.Ordinal);
        var end = text.IndexOf("#### Result shape", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "docs/AUTOMATION.md has no HMI '#### Tools' table followed by '#### Result shape'.");
        var rows = Regex.Matches(text[start..end], @"^\| `([a-z_]+)` \|", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();

        var tools = HmiToolNames();
        Assert.NotEmpty(tools);
        Assert.Equal(rows.Count, rows.Distinct().Count());
        Assert.Equal(tools, new SortedSet<string>(rows, StringComparer.Ordinal));
    }

    [Fact]
    public void DocsNameNoMissingHmiTool()
    {
        var tools = HmiToolNames();
        var files = Directory.GetFiles(Path.Combine(RepoRoot, "docs"), "*.md").Append(Path.Combine(RepoRoot, "README.md"));
        var unknown = files
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"`([a-z]+_hmi_[a-z_]+)`").Select(m => (File: Path.GetFileName(f), Name: m.Groups[1].Value)))
            .Where(x => !tools.Contains(x.Name))
            .Select(x => $"{x.File}: {x.Name}")
            .Distinct()
            .ToList();
        Assert.Empty(unknown);
    }
}
