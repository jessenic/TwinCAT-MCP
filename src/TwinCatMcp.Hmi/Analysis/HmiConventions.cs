using System.Globalization;
using System.Text.RegularExpressions;

namespace TwinCatMcp.Hmi.Analysis;

/// <summary>The house style of a project, so new pages look like the existing ones.</summary>
/// <param name="PageFolders">Folders holding contents and views, with page counts.</param>
/// <param name="UserControlFolders">Folders holding user controls, with counts.</param>
/// <param name="ControlTypes">Most used control types (short names) with instance counts.</param>
/// <param name="CommonSizes">Most common sizes per frequent control type ("TcHmiButton 166x54 (31)").</param>
/// <param name="FontSizes">Most used text font sizes ("16 (120)").</param>
/// <param name="NamedIdShare">Share of controls whose id was named by hand rather than generated ("TcHmi_Controls_…_12").</param>
public sealed record HmiConventionDigest(
    IReadOnlyList<string> PageFolders,
    IReadOnlyList<string> UserControlFolders,
    IReadOnlyList<string> ControlTypes,
    IReadOnlyList<string> CommonSizes,
    IReadOnlyList<string> FontSizes,
    double NamedIdShare,
    int? ViewportWidth,
    int? ViewportHeight);

public static partial class HmiConventions
{
    [GeneratedRegex(@"^TcHmi_Controls_[A-Za-z0-9]+_TcHmi[A-Za-z0-9]+(_\d+)?$")]
    private static partial Regex GeneratedId();

    public static HmiConventionDigest Digest(HmiWorkspace workspace, int top = 10)
    {
        var pages = workspace.Pages;
        static string Folder(string url) => url.Contains('/') ? url[..url.LastIndexOf('/')] : "(root)";

        var pageFolders = pages.Keys.Where(u => !u.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase))
            .GroupBy(Folder).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} ({g.Count()})").ToList();
        var userControlFolders = pages.Keys.Where(u => u.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase))
            .GroupBy(Folder).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} ({g.Count()})").ToList();

        var controls = pages.Values.SelectMany(p => p.Controls).Where(c => c.Depth > 0 && c.ShortType is not null).ToList();
        var types = controls.GroupBy(c => c.ShortType!).OrderByDescending(g => g.Count()).Take(top).ToList();

        var sizes = new List<string>();
        foreach (var group in types.Take(6))
        {
            var common = group.Where(c => c.Width is { IsPixels: true, Value: { } } && c.Height is { IsPixels: true, Value: { } })
                .GroupBy(c => $"{Num(c.Width!.Value!.Value)}x{Num(c.Height!.Value!.Value)}")
                .OrderByDescending(g => g.Count()).FirstOrDefault();
            if (common is not null && common.Count() > 1)
                sizes.Add($"{group.Key} {common.Key} ({common.Count()})");
        }

        var fonts = controls.Select(c => c.GetValue("text-font-size")).Where(v => !string.IsNullOrWhiteSpace(v) && !v!.Contains('%'))
            .GroupBy(v => v!).OrderByDescending(g => g.Count()).Take(5).Select(g => $"{g.Key} ({g.Count()})").ToList();

        var withId = controls.Where(c => !string.IsNullOrEmpty(c.Id)).ToList();
        var named = withId.Count == 0 ? 0 : Math.Round(withId.Count(c => !GeneratedId().IsMatch(c.Id!)) / (double)withId.Count, 2);

        return new HmiConventionDigest(pageFolders, userControlFolders, types.Select(g => $"{g.Key} ({g.Count()})").ToList(), sizes, fonts, named,
            workspace.Project.Config?.ViewportWidth, workspace.Project.Config?.ViewportHeight);
    }

    /// <summary>
    /// How new controls are named: the designer's generated ids ("TcHmi_Controls_Beckhoff_TcHmiButton_3") unless most
    /// existing controls were named by hand, in which case the short type is the stem ("TcHmiButton_3").
    /// </summary>
    public static Authoring.HmiIdStyle IdStyle(HmiConventionDigest digest)
        => digest.NamedIdShare >= 0.5 ? Authoring.HmiIdStyle.Short : Authoring.HmiIdStyle.Generated;

    private static string Num(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
