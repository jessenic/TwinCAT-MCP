namespace TwinCatMcp.Hmi.Project;

public enum HmiIssueSeverity
{
    Error,
    Warning,
    Info,
}

/// <summary>
/// A problem found in an HMI project. <see cref="Code"/> is stable (UNREGISTERED_USERCONTROL, MISSING_FILE, ...) so
/// agents and CI can filter on it; <see cref="Path"/> is the project-relative URL of the file it is about, or null
/// for project-wide issues.
/// </summary>
public sealed record HmiProjectIssue(string Code, HmiIssueSeverity Severity, string? Path, string Message);
