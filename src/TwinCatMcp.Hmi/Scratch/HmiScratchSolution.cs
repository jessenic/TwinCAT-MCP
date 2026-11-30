using System.Text;
using System.Text.RegularExpressions;

namespace TwinCatMcp.Hmi.Scratch;

/// <summary>
/// A solution file holding only the scratch copy's HMI project, so the copy can be opened in an XAE this MCP
/// launches (open_xae_project) when a standalone scratch server is not licensed on the machine. The layout is TE2000's
/// own HMI-only solution (project type <see cref="HmiProjectTypeGuid"/>, platform "TwinCAT HMI").
/// </summary>
public static partial class HmiScratchSolution
{
    public const string HmiProjectTypeGuid = "FE7A1B72-C5B7-4D7C-BB7D-76384D4DE8E1";

    /// <param name="relativeHmiproj">The .hmiproj relative to the solution folder ("HMI\HMI.hmiproj").</param>
    /// <param name="hmiprojText">The .hmiproj text; its ProjectGuid is used when present.</param>
    public static string Generate(string projectName, string relativeHmiproj, string hmiprojText, Guid solutionGuid)
    {
        var match = ProjectGuidElement().Match(hmiprojText);
        var projectGuid = (match.Success && Guid.TryParse(match.Groups[1].Value, out var parsed) ? parsed : Guid.NewGuid()).ToString("B").ToUpperInvariant();
        var include = relativeHmiproj.Replace('/', '\\');
        var builder = new StringBuilder();
        void Line(string text) => builder.Append(text).Append("\r\n");
        Line("Microsoft Visual Studio Solution File, Format Version 12.00");
        Line("# TcXaeShell Solution File, Format Version 11.00");
        Line("VisualStudioVersion = 17.10.35827.194");
        Line("MinimumVisualStudioVersion = 10.0.40219.1");
        Line($"Project(\"{{{HmiProjectTypeGuid}}}\") = \"{projectName}\", \"{include}\", \"{projectGuid}\"");
        Line("EndProject");
        Line("Global");
        Line("\tGlobalSection(SolutionConfigurationPlatforms) = preSolution");
        Line("\t\tDebug|TwinCAT HMI = Debug|TwinCAT HMI");
        Line("\t\tRelease|TwinCAT HMI = Release|TwinCAT HMI");
        Line("\tEndGlobalSection");
        Line("\tGlobalSection(ProjectConfigurationPlatforms) = postSolution");
        foreach (var configuration in new[] { "Debug", "Release" })
        {
            Line($"\t\t{projectGuid}.{configuration}|TwinCAT HMI.ActiveCfg = {configuration}|TwinCAT HMI");
            Line($"\t\t{projectGuid}.{configuration}|TwinCAT HMI.Build.0 = {configuration}|TwinCAT HMI");
        }
        Line("\tEndGlobalSection");
        Line("\tGlobalSection(SolutionProperties) = preSolution");
        Line("\t\tHideSolutionNode = FALSE");
        Line("\tEndGlobalSection");
        Line("\tGlobalSection(ExtensibilityGlobals) = postSolution");
        Line($"\t\tSolutionGuid = {solutionGuid.ToString("B").ToUpperInvariant()}");
        Line("\tEndGlobalSection");
        Line("EndGlobal");
        return builder.ToString();
    }

    [GeneratedRegex(@"<ProjectGuid>\s*\{?([0-9A-Fa-f\-]{36})\}?\s*</ProjectGuid>")]
    private static partial Regex ProjectGuidElement();
}
