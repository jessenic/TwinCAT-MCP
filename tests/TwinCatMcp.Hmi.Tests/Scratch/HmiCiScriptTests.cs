using System.Text.RegularExpressions;

namespace TwinCatMcp.Hmi.Tests.Scratch;

/// <summary>scripts/hmi-ci.ps1 is not compiled with the solution; these checks catch what would make it fail to parse.</summary>
public sealed class HmiCiScriptTests
{
    private static string Script()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "TwinCatMcp.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, "scripts", "hmi-ci.ps1"));
    }

    [Fact]
    public void No_variable_in_a_string_is_followed_by_a_colon()
    {
        // "render $p: ..." is a parse error in PowerShell ($p: reads as a drive-qualified variable); write ${p}:.
        var scopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "env", "script", "global", "local", "private", "using", "variable", "function" };
        var bad = Regex.Matches(Script(), @"(?<!\$)\$(?<name>[A-Za-z_][A-Za-z0-9_]*):(?!:)")
            .Where(m => !scopes.Contains(m.Groups["name"].Value))
            .Select(m => m.Value)
            .ToList();
        Assert.Empty(bad);
    }

    [Fact]
    public void The_script_never_opens_an_XAE_or_writes_PLC_symbols()
    {
        var script = Script();
        Assert.DoesNotContain("open_xae_project", script, StringComparison.Ordinal);
        Assert.DoesNotContain("write_symbol", script, StringComparison.Ordinal);
        Assert.DoesNotContain("allowPreviewWrites", script, StringComparison.Ordinal);
        Assert.Contains("stop_hmi_scratch_server", script, StringComparison.Ordinal);
    }
}
