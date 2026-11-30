using System.Diagnostics;
using TwinCatMcp.Hmi.Catalog;

namespace TwinCatMcp.Hmi.Files;

/// <summary>A nuget.exe restore of an HMI project's packages.config.</summary>
/// <param name="Arguments">The arguments, one per entry, as passed to nuget.exe.</param>
public sealed record HmiNuGetRestorePlan(string NuGetPath, string NuGetSource, IReadOnlyList<string> Arguments, string PackagesConfig,
    string PackagesDirectory, IReadOnlyList<string> Sources, IReadOnlyList<string> Missing);

public sealed record HmiNuGetRestoreResult(int ExitCode, IReadOnlyList<string> Output, IReadOnlyList<string> StillMissing);

/// <summary>
/// Restores the packages of an HMI project without the IDE (Files mode, CI): runs an existing nuget.exe with
/// <c>restore &lt;packages.config&gt; -PackagesDirectory &lt;solution&gt;\Packages -Source &lt;folder&gt; -NonInteractive</c>.
/// nuget.exe is never downloaded: it is the one passed in, <c>TWINCAT_MCP_NUGET</c>, the copy TE2000 installs
/// (<c>TE2000-HMI-Engineering\bin\nuget\nuget.exe</c>) or one on PATH. Sources must be local or UNC folders (by
/// default the Beckhoff offline feed <c>%ProgramData%\Beckhoff\NuGetPackages</c>, which the TE2000 setup fills),
/// so a restore never reaches the internet.
/// </summary>
public static class HmiNuGetRestore
{
    public static string DefaultOfflineFeed => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Beckhoff", "NuGetPackages");

    public static string Te2000NuGet => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        @"Beckhoff\TwinCAT\Functions\TE2000-HMI-Engineering\bin\nuget\nuget.exe");

    /// <summary>nuget.exe to use and where it was found, or null.</summary>
    public static (string Path, string Source)? FindNuGet(string? explicitPath, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return File.Exists(explicitPath) ? (Path.GetFullPath(explicitPath), "parameter") : throw new ArgumentException($"nugetPath '{explicitPath}' does not exist.");
        if (environment("TWINCAT_MCP_NUGET") is { Length: > 0 } fromEnv && File.Exists(fromEnv))
            return (Path.GetFullPath(fromEnv), "TWINCAT_MCP_NUGET");
        if (File.Exists(Te2000NuGet))
            return (Te2000NuGet, "TE2000 installation");
        foreach (var directory in (environment("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), "nuget.exe");
                if (File.Exists(candidate))
                    return (candidate, "PATH");
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    /// <summary>True for a local or UNC folder path (http and other URLs are refused).</summary>
    public static bool IsLocalSource(string source)
        => !source.Contains("://", StringComparison.Ordinal) && Path.IsPathFullyQualified(source);

    /// <exception cref="InvalidOperationException">No packages.config, no nuget.exe, or no usable source.</exception>
    public static HmiNuGetRestorePlan Plan(string projectDirectory, string? nugetPath, IReadOnlyList<string>? sources)
    {
        var packages = HmiPackages.Read(projectDirectory);
        if (packages.PackagesConfigPath is null)
            throw new InvalidOperationException($"'{projectDirectory}' has no packages.config; there is nothing to restore.");
        if (packages.PackagesFolder is null)
            throw new InvalidOperationException("No Packages folder or solution file was found above the project; pass the solution's folder layout as the IDE has it.");
        var nuget = FindNuGet(nugetPath) ?? throw new InvalidOperationException(
            $"nuget.exe was not found (not at {Te2000NuGet}, not in TWINCAT_MCP_NUGET, not on PATH). Pass nugetPath to an existing nuget.exe; this MCP never downloads it.");
        var feeds = (sources is { Count: > 0 } ? sources : [DefaultOfflineFeed]).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        foreach (var feed in feeds)
        {
            if (!IsLocalSource(feed))
                throw new InvalidOperationException($"Source '{feed}' is not a local or UNC folder; restores here never reach a remote feed. Restore from a folder (e.g. the Beckhoff offline feed {DefaultOfflineFeed}).");
            if (!Directory.Exists(feed))
                throw new InvalidOperationException($"Source folder '{feed}' does not exist.");
        }
        var arguments = new List<string> { "restore", packages.PackagesConfigPath, "-PackagesDirectory", packages.PackagesFolder, "-NonInteractive" };
        foreach (var feed in feeds)
        {
            arguments.Add("-Source");
            arguments.Add(feed);
        }
        return new HmiNuGetRestorePlan(nuget.Path, nuget.Source, arguments, packages.PackagesConfigPath, packages.PackagesFolder, feeds,
            packages.Packages.Where(p => !p.Restored).Select(p => $"{p.Id} {p.Version}").ToList());
    }

    public static async Task<HmiNuGetRestoreResult> RunAsync(HmiNuGetRestorePlan plan, string projectDirectory, TimeSpan timeout, CancellationToken ct)
    {
        var info = new ProcessStartInfo(plan.NuGetPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = projectDirectory,
        };
        foreach (var argument in plan.Arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("nuget.exe did not start.");
        process.StandardInput.Close();
        var output = new List<string>();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw new TimeoutException($"nuget.exe restore did not finish within {timeout.TotalSeconds:0} s and was stopped.");
        }
        foreach (var text in new[] { await stdout, await stderr })
            output.AddRange(text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var after = HmiPackages.Read(projectDirectory);
        return new HmiNuGetRestoreResult(process.ExitCode, output.TakeLast(40).ToList(),
            after.Packages.Where(p => !p.Restored).Select(p => $"{p.Id} {p.Version}").ToList());
    }
}
