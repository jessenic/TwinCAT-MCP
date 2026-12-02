using System.Globalization;
using System.Text;

namespace TwinCatMcp.Source;

/// <summary>A code file a tool wrote instead of returning the text inline.</summary>
public sealed record CodeFileInfo(string Path, long Bytes, string Sha256);

/// <summary>
/// Rules for the file paths the code tools take: large graphical bodies can be read into a file and written from
/// one, so they need not travel through the agent's context. Input files are only read. Output files are always
/// new files, in a directory the caller names or under the temp folder; nothing is ever overwritten, so a project
/// file cannot be replaced through these parameters.
/// </summary>
public static class ToolFilePaths
{
    /// <summary>Largest input file accepted (a 430 kB diagram is large; 16 MB is far beyond any PLC body).</summary>
    public const long MaxInputBytes = 16 * 1024 * 1024;

    private static readonly string[] OutputExtensions = [".xml", ".st", ".txt"];

    /// <summary>Default output directory: %TEMP%\TwinCatMcp\plc-code.</summary>
    public static string DefaultOutputDirectory => Path.Combine(Path.GetTempPath(), "TwinCatMcp", "plc-code");

    /// <summary>The text of a parameter that is given either inline or as a file path: exactly one of the two.</summary>
    public static string TextOrFile(string? text, string? filePath, string textParameter, string fileParameter)
    {
        var hasFile = !string.IsNullOrWhiteSpace(filePath);
        if (text is not null && hasFile)
            throw new ArgumentException($"Give {textParameter} or {fileParameter}, not both.");
        if (hasFile)
            return ReadInput(filePath!, fileParameter);
        return text ?? throw new ArgumentException($"Give {textParameter} (the text) or {fileParameter} (an absolute path of a file holding it).");
    }

    /// <summary>Reads a text file given by the caller, after checking the path.</summary>
    public static string ReadInput(string path, string parameterName)
    {
        var full = RequireAbsolute(path, parameterName);
        if (IsInSystemFolder(full))
            throw new ArgumentException($"{parameterName}: '{full}' is inside a TwinCAT or Windows system folder; such files are not read.");
        var info = new FileInfo(full);
        if (!info.Exists)
            throw new FileNotFoundException($"{parameterName}: file not found.", full);
        if (info.Length > MaxInputBytes)
            throw new ArgumentException($"{parameterName}: '{full}' is {info.Length} bytes; the limit is {MaxInputBytes} bytes.");
        // UTF-8 (with or without BOM) is what this server writes; a UTF-16 BOM is detected as well.
        using var reader = new StreamReader(new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Writes <paramref name="text"/> to a new file named after <paramref name="baseName"/> plus a timestamp in
    /// <paramref name="directory"/> (default: <see cref="DefaultOutputDirectory"/>). Never overwrites a file.
    /// </summary>
    public static CodeFileInfo WriteOutput(string? directory, string baseName, string extension, string text)
    {
        if (!OutputExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Output files are {string.Join(", ", OutputExtensions)} only.");

        var target = string.IsNullOrWhiteSpace(directory) ? DefaultOutputDirectory : RequireAbsolute(directory, "outputDirectory");
        if (IsInSystemFolder(target))
            throw new ArgumentException($"outputDirectory: '{target}' is inside a TwinCAT or Windows system folder; nothing is written there.");
        if (File.Exists(target))
            throw new ArgumentException($"outputDirectory: '{target}' is a file. Name a directory; the file name is chosen by the tool.");
        Directory.CreateDirectory(target);

        var safeName = new string(baseName.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '_').ToArray()).Trim('.', '_');
        if (safeName.Length == 0) safeName = "code";
        if (safeName.Length > 80) safeName = safeName[..80];
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);

        for (var attempt = 0; ; attempt++)
        {
            var path = Path.Combine(target, $"{safeName}-{stamp}{(attempt == 0 ? "" : $"-{attempt}")}{extension.ToLowerInvariant()}");
            try
            {
                // CreateNew: an existing file (a project file, an earlier export) is never replaced.
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(bytes);
                return new CodeFileInfo(path, bytes.LongLength, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
            }
            catch (IOException) when (File.Exists(path) && attempt < 20)
            {
            }
        }
    }

    private static string RequireAbsolute(string path, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException($"{parameterName} must be an absolute path.");
        return Path.GetFullPath(path);
    }

    /// <summary>Whether a path lies in a TwinCAT installation/boot folder or the Windows directory.</summary>
    public static bool IsInSystemFolder(string fullPath)
    {
        foreach (var root in SystemFolders())
        {
            if (fullPath.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static IEnumerable<string> SystemFolders()
    {
        static string? Clean(string? path) => string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);

        var candidates = new List<string?>();
        if (OperatingSystem.IsWindows())
        {
            var systemDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";
            candidates.Add(Path.Combine(systemDrive, "TwinCAT"));
            candidates.Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData })
            {
                if (Environment.GetFolderPath(folder) is { Length: > 0 } path)
                    candidates.Add(Path.Combine(path, "Beckhoff"));
            }
        }
        // TWINCAT3DIR is "<install>\3.1\"; its parent is the TwinCAT installation root.
        if (Environment.GetEnvironmentVariable("TWINCAT3DIR") is { Length: > 0 } tc3 && Path.IsPathFullyQualified(tc3))
            candidates.Add(Path.GetDirectoryName(Path.GetFullPath(tc3).TrimEnd(Path.DirectorySeparatorChar)));

        return candidates.Select(Clean).Where(p => p is { Length: > 3 }).Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
