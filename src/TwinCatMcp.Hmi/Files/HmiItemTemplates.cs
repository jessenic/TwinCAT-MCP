namespace TwinCatMcp.Hmi.Files;

/// <summary>The page kinds a new item can be.</summary>
public enum HmiNewItemKind
{
    View,
    Content,
    UserControl,
}

/// <summary>
/// The files TE2000's item templates write for a new view, content or user control
/// (<c>Templates\ItemTemplates\TwinCAT HMI\&lt;Kind&gt;_Hmi</c>): the installed template when it can be read, else
/// the TE2000 14.x template built in here (verified byte for byte against IDE output, see docs/HMI.md). The IDE
/// replaces <c>$TargetIdentifier$</c> with the file name and <c>$relativedestinationdirectory$</c> with the
/// framework package's runtime folder relative to the new file's folder.
/// </summary>
public static class HmiItemTemplates
{
    /// <summary>The installed item templates (TE2000 14.x layout).</summary>
    public static string DefaultTemplatesDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        @"Beckhoff\TwinCAT\Functions\TE2000-HMI-Engineering\Templates\ItemTemplates\TwinCAT HMI");

    public const string BuiltInView =
        "<div\r\n  id=\"$TargetIdentifier$\"\r\n  data-tchmi-type=\"TcHmi.Controls.System.TcHmiView\"\r\n  data-tchmi-top=\"0\"\r\n  data-tchmi-left=\"0\"\r\n" +
        "  data-tchmi-width-mode=\"Content\"\r\n  data-tchmi-min-width=\"100\"\r\n  data-tchmi-min-width-unit=\"%\"\r\n  data-tchmi-height-mode=\"Content\"\r\n" +
        "  data-tchmi-min-height=\"100\"\r\n  data-tchmi-min-height-unit=\"%\"\r\n  data-tchmi-background-image-height=\"100\"\r\n  data-tchmi-background-image-width=\"100\"\r\n" +
        "  data-tchmi-background-image-height-unit=\"%\"\r\n  data-tchmi-background-image-width-unit=\"%\"\r\n></div>\r\n";

    public const string BuiltInContent =
        "<div\r\n  id=\"$TargetIdentifier$\"\r\n  data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\"\r\n  data-tchmi-top=\"0\"\r\n  data-tchmi-left=\"0\"\r\n" +
        "  data-tchmi-width=\"800\"\r\n  data-tchmi-height=\"640\"\r\n></div>\r\n";

    public const string BuiltInUserControl =
        "<div\r\n  id=\"$TargetIdentifier$\"\r\n  data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControl\"\r\n  data-tchmi-top=\"0\"\r\n  data-tchmi-left=\"0\"\r\n" +
        "  data-tchmi-width=\"100\"\r\n  data-tchmi-height=\"100\"\r\n  data-tchmi-width-unit=\"%\"\r\n  data-tchmi-height-unit=\"%\"\r\n" +
        "  data-tchmi-creator-viewport-width=\"500\"\r\n  data-tchmi-creator-viewport-height=\"500\"\r\n></div>\r\n";

    public const string BuiltInUserControlConfig =
        "{\r\n  \"$schema\": \"$relativedestinationdirectory$/Schema/UserControlConfig.Schema.json\",\r\n  \"parameters\": []\r\n}\r\n";

    /// <summary>The page file's text for a new item named <paramref name="name"/> (its root control id).</summary>
    public static string Page(HmiNewItemKind kind, string name, string? templatesDirectory = null)
    {
        var (folder, file, builtIn) = kind switch
        {
            HmiNewItemKind.View => ("View_Hmi", "View.view", BuiltInView),
            HmiNewItemKind.Content => ("Content_Hmi", "Partial.content", BuiltInContent),
            _ => ("UserControl_Hmi", "UserControl.usercontrol", BuiltInUserControl),
        };
        return Read(templatesDirectory, folder, file, builtIn).Replace("$TargetIdentifier$", name, StringComparison.Ordinal);
    }

    /// <summary>
    /// A new user control's .usercontrol.json. <paramref name="frameworkRuntimeDirectory"/> is
    /// <c>Packages\Beckhoff.TwinCAT.HMI.Framework.&lt;v&gt;\runtimes\native1.12-tchmi</c> of the project's pinned
    /// framework (it need not be restored); the $schema is written relative to the JSON file's folder, as the IDE does.
    /// </summary>
    public static string UserControlConfig(string jsonFullPath, string frameworkRuntimeDirectory, string? templatesDirectory = null)
    {
        var relative = Path.GetRelativePath(Path.GetDirectoryName(Path.GetFullPath(jsonFullPath))!, Path.GetFullPath(frameworkRuntimeDirectory)).Replace('\\', '/');
        var destination = "./" + relative;
        return Read(templatesDirectory, "UserControl_Hmi", "UserControl.usercontrol.json", BuiltInUserControlConfig)
            .Replace("$relativedestinationdirectory$", destination, StringComparison.Ordinal);
    }

    private static string Read(string? templatesDirectory, string folder, string file, string builtIn)
    {
        try
        {
            var path = Path.Combine(templatesDirectory ?? DefaultTemplatesDirectory, folder, file);
            if (File.Exists(path))
            {
                var text = File.ReadAllText(path);
                return text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return builtIn;
    }
}
