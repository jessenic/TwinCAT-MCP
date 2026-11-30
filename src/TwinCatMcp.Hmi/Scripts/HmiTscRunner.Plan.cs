using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Scripts;

/// <summary>What one tsc run would compile and write, asked from the compiler itself before it runs.</summary>
/// <param name="Sources">Full paths of the program's emitting sources (.ts, .tsx, .mts, .cts; not declaration files), imports included.</param>
/// <param name="Outputs">Full paths of the files tsc can write for them (.js, .d.ts, .js.map next to each source).</param>
/// <param name="Redirect">The compiler option that sends outputs elsewhere (outDir, declarationDir, outFile, out), or null.</param>
/// <param name="Problem">Why the program could not be listed; the other members are then empty.</param>
public sealed record HmiTscProgram(IReadOnlyList<string> Sources, IReadOnlyList<string> Outputs, string? Redirect, string? Problem)
{
    /// <summary>
    /// Why tsc must not run for this program: an output that would be written outside the project or into a folder
    /// the MCP never writes (Server/**, bin, Packages, node_modules …), or a redirected output whose place is not
    /// predicted. Null when it may run.
    /// </summary>
    public string? WriteRefusal(string projectDirectory, bool ideMode)
    {
        if (Problem is not null)
            return Problem;
        if (Redirect is not null)
            return $"The project's TypeScript options set {Redirect}, which sends compiler outputs to a folder this tool does not check; compile it in XAE instead.";
        foreach (var output in Outputs)
        {
            if (HmiTscRunner.ProjectUrl(output, projectDirectory) is not { } url)
                return $"tsc would write '{output}', outside the HMI project; compile it in XAE instead.";
            if (HmiPathPolicy.WriteRefusal(url, ideMode) is { } refusal)
                return $"tsc would write {url}: {refusal} Exclude the source in tsconfig or move it.";
        }
        return null;
    }
}

public static partial class HmiTscRunner
{
    private static readonly string[] RedirectOptions = ["outDir", "declarationDir", "outFile", "out"];

    /// <summary>
    /// Asks tsc which files the program of <paramref name="configPath"/> contains (--listFilesOnly, which follows
    /// imports) and which options it ends up with (--showConfig, which follows "extends"), and predicts what an emit
    /// writes. Writes nothing.
    /// </summary>
    public static async Task<HmiTscProgram> PlanAsync(string node, string tsc, string projectDirectory, string configPath, TimeSpan timeout, CancellationToken ct)
    {
        var config = await RunNodeAsync(node, [tsc, "-p", configPath, "--showConfig"], projectDirectory, timeout, ct);
        if (config.TimedOut || config.ExitCode != 0)
            return Failed($"tsc --showConfig failed ({(config.TimedOut ? "timed out" : "exit code " + config.ExitCode)}): {Tail(config.Output)}");
        string? redirect = null;
        try
        {
            using var document = JsonDocument.Parse(config.Output, HmiJsonSchema.Options);
            if (document.RootElement.TryGetProperty("compilerOptions", out var options) && options.ValueKind == JsonValueKind.Object)
                redirect = RedirectOptions.FirstOrDefault(o => options.TryGetProperty(o, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Length > 0);
        }
        catch (JsonException ex) { return Failed($"tsc --showConfig printed no JSON ({ex.Message})."); }

        var list = await RunNodeAsync(node, [tsc, "-p", configPath, "--listFilesOnly"], projectDirectory, timeout, ct);
        if (list.TimedOut)
            return Failed("tsc --listFilesOnly timed out.");
        var files = list.Output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0 && Path.IsPathRooted(l) && HasSourceExtension(l)).ToList();
        if (files.Count == 0 && list.ExitCode != 0)
            return Failed($"tsc --listFilesOnly failed (exit code {list.ExitCode}): {Tail(list.Output)}");
        var sources = files.Where(f => !IsDeclaration(f)).Select(f => Path.GetFullPath(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new HmiTscProgram(sources, sources.SelectMany(OutputsOf).ToList(), redirect, null);

        static HmiTscProgram Failed(string problem) => new([], [], null, problem);
    }

    /// <summary>The files tsc writes next to <paramref name="source"/> without outDir.</summary>
    public static IEnumerable<string> OutputsOf(string source)
    {
        var stem = Path.ChangeExtension(source, null);
        var (js, dts) = Path.GetExtension(source).ToLowerInvariant() switch
        {
            ".mts" => (".mjs", ".d.mts"),
            ".cts" => (".cjs", ".d.cts"),
            _ => (".js", ".d.ts"),
        };
        return [stem + js, stem + dts, stem + js + ".map"];
    }

    /// <summary>The project URL of <paramref name="path"/>, or null when it is outside the project (under any spelling of either path).</summary>
    public static string? ProjectUrl(string path, string projectDirectory)
    {
        var url = ToProjectPath(path, projectDirectory);
        if (!Path.IsPathRooted(url))
            return url;
        try
        {
            var root = HmiPathIdentity.Normalize(projectDirectory) + Path.DirectorySeparatorChar;
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (directory is null)
                return null;
            var full = Path.Combine(HmiPathIdentity.Normalize(directory) + Path.DirectorySeparatorChar, Path.GetFileName(path));
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? HmiPaths.ToUrl(full[root.Length..]) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool HasSourceExtension(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".ts" or ".tsx" or ".mts" or ".cts";

    private static bool IsDeclaration(string path)
        => path.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".d.mts", StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".d.cts", StringComparison.OrdinalIgnoreCase);

    private static string Tail(string output) => (output.Length > 600 ? output[^600..] : output).Trim();

    private static async Task<(int ExitCode, bool TimedOut, string Output)> RunNodeAsync(string node, IReadOnlyList<string> arguments, string workingDirectory,
        TimeSpan timeout, CancellationToken ct)
    {
        var start = new ProcessStartInfo(node)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {node}.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(timeout);
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                // Only this process (never by name): it was started here.
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                if (ct.IsCancellationRequested)
                    throw;
                return (-1, true, (await SafeAsync(stdout)) + (await SafeAsync(stderr)));
            }
        }
        return (process.ExitCode, false, (await SafeAsync(stdout)) + (await SafeAsync(stderr)));
    }
}
