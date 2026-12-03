namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// The scratch folder and the TwinCAT project template of the E2E classes. TWINCAT_PROBE_SCRATCH puts the scratch
/// folders one level down (plc-scratch\&lt;name&gt;\...), so one run's solutions stay together. TWINCAT_E2E_TCVERSION
/// (for example 3.1.4024.78) pins the scratch project to that TwinCAT build with TcVersionFixed="true".
/// </summary>
internal static class E2eScratch
{
    /// <summary>A new folder name under %LOCALAPPDATA%\TwinCatMcp\plc-scratch (not created here).</summary>
    public static string Folder(string prefix, int length)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "plc-scratch");
        if (Environment.GetEnvironmentVariable("TWINCAT_PROBE_SCRATCH") is { Length: > 0 } scratch)
            root = Path.Combine(root, scratch);
        return Path.Combine(root, $"{prefix}-{Guid.NewGuid():N}"[..length]);
    }

    /// <summary>
    /// The template for AddTwinCatProjectAsync: the installed default, or with TWINCAT_E2E_TCVERSION a pinned
    /// template written into <paramref name="folder"/>.
    /// </summary>
    public static string Template(string folder)
    {
        if (Environment.GetEnvironmentVariable("TWINCAT_E2E_TCVERSION") is not { Length: > 0 } version)
            return DefaultTemplate();
        Directory.CreateDirectory(folder);
        var pinned = Path.Combine(folder, "Pinned.tsproj");
        File.WriteAllText(pinned, $"<?xml version=\"1.0\"?>\r\n<TcSmProject TcSmVersion=\"1.0\" TcVersion=\"{version}\" TcVersionFixed=\"true\">\r\n\t<Project/>\r\n</TcSmProject>\r\n");
        return pinned;
    }

    /// <summary>
    /// Adds the PLC project. A pinned TwinCAT version makes XAE switch the remote manager and reload the project
    /// first; until then the call fails with "no longer available", so it is retried.
    /// </summary>
    public static async Task<T> AddPlcProjectAsync<T>(Func<Task<T>> add, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await add();
            }
            catch (InvalidOperationException ex) when (attempt < 12 && ex.Message.Contains("no longer available"))
            {
                await Task.Delay(5000, ct);
            }
        }
    }

    private static string DefaultTemplate()
    {
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("TWINCAT3DIR") is { Length: > 0 } tc3)
            candidates.Add(Path.Combine(tc3, "Components", "Base", "PrjTemplate", "TwinCAT Project.tsproj"));
        foreach (var programFiles in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
            candidates.Add(Path.Combine(Environment.GetFolderPath(programFiles), "Beckhoff", "TwinCAT", "3.1", "Components", "Base", "PrjTemplate", "TwinCAT Project.tsproj"));
        candidates.Add(@"C:\TwinCAT\3.1\Components\Base\PrjTemplate\TwinCAT Project.tsproj");
        return candidates.FirstOrDefault(File.Exists)
               ?? throw new FileNotFoundException("TwinCAT Project.tsproj template not found; looked in: " + string.Join("; ", candidates));
    }
}
