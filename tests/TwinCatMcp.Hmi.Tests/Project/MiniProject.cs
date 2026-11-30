namespace TwinCatMcp.Hmi.Tests.Project;

/// <summary>
/// A temp copy of Fixtures/Project/Mini with the state git cannot carry: file times (Stale.js older than its .ts,
/// the other .js newer) and the folders the scan must skip (an IDE backup_* folder and bin, both git-ignored).
/// </summary>
internal sealed class MiniProject : IDisposable
{
    public MiniProject()
    {
        Root = Path.Combine(Path.GetTempPath(), "hmi-project-tests", Guid.NewGuid().ToString("N"));
        Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Project", "Mini"), Root);

        var now = DateTime.UtcNow;
        foreach (var file in Directory.EnumerateFiles(HmiDirectory, "*.ts", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(file, now.AddMinutes(-10));
        foreach (var file in Directory.EnumerateFiles(HmiDirectory, "*.js", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(file, now);
        File.SetLastWriteTimeUtc(Path.Combine(HmiDirectory, "Functions", "Stale.js"), now.AddHours(-1));

        Write(@"backup_2024-01-01T00_00_00.0000000Z.Server\Old.content", "<div></div>");
        Write(@"backup_2024-01-01T00_00_00.0000000Z.Server\Old.js", "// old");
        Write(@"bin\Built.content", "<div></div>");
        Write(@".engineering_servers\HMI\Orphan.js", "// server working folder");
    }

    public string Root { get; }
    public string HmiDirectory => Path.Combine(Root, "HMI");
    public string HmiprojPath => Path.Combine(HmiDirectory, "HMI.hmiproj");
    public string SolutionPath => Path.Combine(Root, "Mini.sln");

    public void Write(string relative, string text)
    {
        var path = Path.Combine(HmiDirectory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    public void Delete(string relative) => File.Delete(Path.Combine(HmiDirectory, relative));

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
    }

    // The SDK leaves *.sln and *.*proj out of the default items, so the fixture keeps them as *.fixture.
    private static void Copy(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".fixture", StringComparison.Ordinal))
                name = name[..^".fixture".Length];
            File.Copy(file, Path.Combine(target, name));
        }
        foreach (var directory in Directory.EnumerateDirectories(source))
            Copy(directory, Path.Combine(target, Path.GetFileName(directory)));
    }
}

/// <summary>
/// Real HMI projects on this machine for the opt-in corpus tests (read-only; nothing is ever written to them). Each
/// variable names a project folder (the one holding the .hmiproj); a test whose variable is unset or names a missing
/// folder is skipped.
/// <list type="bullet">
/// <item><c>TWINCAT_HMI_CORPUS</c>: a 14.x project, ideally with restored packages and a PLC .tmc next to it.</item>
/// <item><c>TWINCAT_HMI_CORPUS_2</c>: a 1.12-generation project (Framework 12.x packages).</item>
/// <item><c>TWINCAT_HMI_CORPUS_LEGACY</c>: one or more older-layout projects (Server\Extensions\TcHmiSrv config),
/// separated by ';'.</item>
/// </list>
/// </summary>
public static class HmiCorpus
{
    public const string Project14Variable = "TWINCAT_HMI_CORPUS";
    public const string Project112Variable = "TWINCAT_HMI_CORPUS_2";
    public const string LegacyVariable = "TWINCAT_HMI_CORPUS_LEGACY";

    /// <summary>The existing folders a variable names, in order.</summary>
    public static IReadOnlyList<string> Folders(string variable) =>
        (Environment.GetEnvironmentVariable(variable) ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(f => Path.GetFullPath(Environment.ExpandEnvironmentVariables(f)).TrimEnd('\\'))
            .Where(Directory.Exists)
            .ToList();

    /// <summary>The first existing folder a variable names; only call it from a test its attribute did not skip.</summary>
    public static string Folder(string variable) =>
        Folders(variable).FirstOrDefault() ?? throw new InvalidOperationException($"{variable} names no existing folder.");

    public static string Project14 => Folder(Project14Variable);
    public static string Project112 => Folder(Project112Variable);

    /// <summary>The single .hmiproj in a project folder.</summary>
    public static string Hmiproj(string folder) => Assert.Single(Directory.GetFiles(folder, "*.hmiproj"));
}

/// <summary>Opt-in test against a real project named by one of the <see cref="HmiCorpus"/> variables (read-only).</summary>
public sealed class HmiCorpusFactAttribute : FactAttribute
{
    public HmiCorpusFactAttribute(string variable = HmiCorpus.Project14Variable)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
            Skip = $"Set {variable} to a real HMI project folder to run this test (read-only).";
        else if (HmiCorpus.Folders(variable).Count == 0)
            Skip = $"{variable} names no existing folder on this machine.";
    }
}
