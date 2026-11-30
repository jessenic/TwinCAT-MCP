using System.Runtime.CompilerServices;
using System.Text;
using TwinCatMcp.Hmi.Preview;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Hmi.Tests.Catalog;
using TwinCatMcp.Hmi.Tests.Project;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.PreviewLayout;

/// <summary>
/// Calibration of <see cref="HmiLayoutAnalyzer"/> on the pages of the project named by TWINCAT_HMI_CORPUS, laid out
/// statically by <see cref="StaticLayoutApproximation"/> (no server, read-only): prints the finding counts per page and
/// code. The geometry fixtures in PreviewLayout/Fixtures are not taken from any project: they are the synthetic pages
/// of <see cref="SyntheticLayoutPages"/>, rewritten with TWINCAT_HMI_LAYOUT_WRITE_FIXTURES=1 and checked against that
/// code by <see cref="Fixtures_MatchTheSyntheticPages"/>. Never commit a fixture harvested from a real project.
/// </summary>
public class LayoutCalibrationTests(ITestOutputHelper output)
{
    public const double ViewportWidth = 1366;   // a common panel resolution
    public const double ViewportHeight = 768;

    /// <summary>Desktop.view and every content the project lists, by project URL.</summary>
    public static IReadOnlyList<string> CorpusPages(string projectDirectory) =>
        ["Desktop.view", .. HmiProject.Load(HmiCorpus.Hmiproj(projectDirectory)).Items
            .Where(i => i.Kind == HmiItemKind.Content)
            .Select(i => i.Url)
            .Order(StringComparer.OrdinalIgnoreCase)];

    // The fixtures kept in the repository: a view and two dense pages (user controls, a region, a scrolling list).
    public static readonly (string Fixture, Func<HmiHarvestPage> Build)[] FixturePages =
    [
        ("start-view.harvest.json", SyntheticLayoutPages.StartView),
        ("settings-page.harvest.json", SyntheticLayoutPages.SettingsPage),
        ("motor-overview.harvest.json", SyntheticLayoutPages.MotorOverview),
    ];

    public static string FixtureDirectory([CallerFilePath] string source = "") => Path.Combine(Path.GetDirectoryName(source)!, "Fixtures");

    [HmiCorpusProjectFact]
    public void CalibrateCorpusStatic()
    {
        var root = HmiCorpusProjectFactAttribute.ProjectDirectory;
        var totals = HmiLayoutAnalyzer.Codes.ToDictionary(c => c, _ => 0);
        var report = new StringBuilder();
        int controls = 0, bound = 0, unknown = 0;
        foreach (var page in CorpusPages(root).Where(p => File.Exists(Path.Combine(root, p))))
        {
            var (harvest, b, u) = StaticLayoutApproximation.Build(root, page, ViewportWidth, ViewportHeight);
            var findings = HmiLayoutAnalyzer.Analyze(harvest.Controls, harvest.Viewport);
            controls += harvest.Controls.Count;
            bound += b;
            unknown += u;
            report.AppendLine($"{page}: {harvest.Controls.Count} controls, {harvest.Controls.Count(c => c.Visible)} visible; "
                + string.Join(", ", findings.GroupBy(f => f.Code).Select(g => $"{g.Key} {g.Count()}")));
            foreach (var f in findings)
            {
                totals[f.Code] = totals.GetValueOrDefault(f.Code) + 1;
                report.AppendLine($"    {f.Code} {string.Join(" / ", f.ControlIds)}: {f.Message}");
            }
        }
        output.WriteLine($"{controls} controls ({bound} with bound visibility left out, {unknown} without a static size)");
        output.WriteLine(string.Join(", ", totals.Select(t => $"{t.Key} {t.Value}")));
        output.WriteLine(report.ToString());
        Assert.True(controls > 100);
    }

    /// <summary>Rewrites the fixtures from <see cref="SyntheticLayoutPages"/> (opt-in): ids become type_n.</summary>
    [Fact]
    public void WriteFixtures()
    {
        if (Environment.GetEnvironmentVariable("TWINCAT_HMI_LAYOUT_WRITE_FIXTURES") != "1")
            return;
        Directory.CreateDirectory(FixtureDirectory());
        foreach (var (fixture, build) in FixturePages)
            File.WriteAllText(Path.Combine(FixtureDirectory(), fixture), FixtureJson(build()));
    }

    /// <summary>The committed fixtures are exactly what the synthetic pages produce, so none of them comes from a real project.</summary>
    [Fact]
    public void Fixtures_MatchTheSyntheticPages()
    {
        foreach (var (fixture, build) in FixturePages)
        {
            var committed = File.ReadAllText(Path.Combine(FixtureDirectory(), fixture)).ReplaceLineEndings("\n");
            Assert.True(committed == FixtureJson(build()), $"{fixture} differs from SyntheticLayoutPages; rerun WriteFixtures with TWINCAT_HMI_LAYOUT_WRITE_FIXTURES=1.");
        }
    }

    // One control per line: small enough for the repository, still readable in a diff.
    private static string FixtureJson(HmiHarvestPage page) =>
        HmiHarvest.ToJson(Anonymize(page), indented: false)
            .Replace("\"controls\":[{", "\"controls\":[" + "\n" + "{", StringComparison.Ordinal)
            .Replace("},{\"index\"", "}," + "\n" + "{\"index\"", StringComparison.Ordinal) + "\n";

    internal static HmiHarvestPage Anonymize(HmiHarvestPage page)
    {
        var counters = new Dictionary<string, int>();
        var ids = new Dictionary<int, string>();
        foreach (var c in page.Controls)
        {
            var n = counters[c.ShortType] = counters.GetValueOrDefault(c.ShortType) + 1;
            ids[c.Index] = $"{c.ShortType}_{n}";
        }
        string? Id(int? index) => index is { } i && ids.TryGetValue(i, out var id) ? id : null;
        var controls = page.Controls.Select(c => c with
        {
            Id = ids[c.Index],
            ParentId = Id(c.ParentIndex),
            ClippedById = Id(c.ClippedByIndex),
            Text = c.Text is { } t ? t with { Value = new string('x', t.Value.Length) } : null,
        }).ToList();
        return page with { Controls = controls };
    }
}
