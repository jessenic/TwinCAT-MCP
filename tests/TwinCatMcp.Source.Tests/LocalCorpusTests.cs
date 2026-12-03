using System.Xml.Linq;
using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Source.Tests;

/// <summary>Runs only when TWINCAT_CORPUS_DIR names a folder of TwinCAT PLC projects; nothing there is written.</summary>
public sealed class LocalCorpusFactAttribute : FactAttribute
{
    public LocalCorpusFactAttribute()
    {
        if (!Directory.Exists(Environment.GetEnvironmentVariable("TWINCAT_CORPUS_DIR")))
            Skip = "Set TWINCAT_CORPUS_DIR to a folder of TwinCAT PLC projects to check the file reader against them.";
    }
}

/// <summary>
/// Every PLC object file of a local corpus: the bytes a save would write equal the file, every declaration and ST
/// body reads as an XML reader sees it, and every graphical body parses, canonicalises and minifies cleanly.
/// </summary>
public sealed class LocalCorpusTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [LocalCorpusFact]
    public void Every_file_round_trips_and_every_graphical_body_is_understood()
    {
        var root = Environment.GetEnvironmentVariable("TWINCAT_CORPUS_DIR")!;
        var files = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".tcpou" or ".tcgvl" or ".tcdut")
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}") && !f.Contains("worktrees"))
            .ToList();
        var problems = new List<string>();
        var (checkedFiles, bodies) = (0, 0);

        foreach (var file in files)
        {
            TcPlcObjectDocument doc;
            try { doc = TcPlcObjectDocument.Load(file); }
            catch (Exception ex) when (ex is System.Xml.XmlException or InvalidDataException) { continue; }   // not a PLC object file
            checkedFiles++;

            if (!File.ReadAllBytes(file).AsSpan().SequenceEqual(doc.RenderBytes()))
                problems.Add($"{file}: a save would change the bytes");

            var parsed = XDocument.Load(file, LoadOptions.PreserveWhitespace);
            foreach (var declaration in parsed.Descendants("Declaration"))
            {
                if (declaration.Nodes().OfType<XText>().Count(t => t is XCData) > 1)
                    problems.Add($"{file}: note, split CDATA in a declaration");
            }

            if (doc.GetGraphicalImplementationXml() is not { } xml)
                continue;
            bodies++;
            try
            {
                var body = GraphicalBody.Parse(xml);
                var stored = parsed.Root!.Descendants("Implementation").First().Elements().First();
                if (GraphicalXml.Canonical(xml) != GraphicalXml.Canonical(stored.ToString(SaveOptions.DisableFormatting)))
                    problems.Add($"{file}: canonical form differs between the raw span and the parsed element");
                if (GraphicalXml.Canonical(GraphicalXml.Minify(xml)) != body.Canonical())
                    problems.Add($"{file}: minify changes the canonical form");
                if (body.TypeListIssues() is { Count: > 0 } issues)
                    problems.Add($"{file}: {string.Join(" ", issues)}");
                _ = body.SemanticFingerprint();
                _ = GraphicalCodeRenderer.Render(xml);
            }
            catch (Exception ex)
            {
                problems.Add($"{file}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        output.WriteLine($"{checkedFiles} files, {bodies} graphical bodies, {problems.Count(p => p.Contains(": note,"))} split CDATA declarations.");
        Assert.True(checkedFiles > 0, "No PLC object files found.");
        var failures = problems.Where(p => !p.Contains(": note,")).ToList();
        Assert.True(failures.Count == 0, $"{checkedFiles} files, {bodies} graphical bodies:\n" + string.Join("\n", failures.Take(30)));
    }
    /// <summary>
    /// Every member of every POU is listed, read and rendered; writing a member's own text back plans no change, and
    /// a changed ST member body (in memory, nothing is saved) changes only that element's bytes.
    /// </summary>
    [LocalCorpusFact]
    public void Every_member_is_listed_read_and_written_in_place()
    {
        var root = Environment.GetEnvironmentVariable("TWINCAT_CORPUS_DIR")!;
        var files = Directory.EnumerateFiles(root, "*.TcPOU", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}") && !f.Contains("worktrees"));
        var failures = new List<string>();
        var (members, graphical, written) = (0, 0, 0);
        var summary = new Models.PlcObjectSummary("x", Models.PlcObjectKind.Pou, "x", "", DateTimeOffset.MinValue);
        foreach (var file in files)
        {
            TcPlcObjectDocument doc;
            try { doc = TcPlcObjectDocument.Load(file); }
            catch (Exception ex) when (ex is System.Xml.XmlException or InvalidDataException) { continue; }
            var original = doc.RenderBytes();
            foreach (var member in doc.Members())
            {
                members++;
                var path = member.Name.Split('.');
                var target = new PlcTarget(summary with { Name = doc.Name }, path, $"{doc.Name}.{member.Name}", member);
                try
                {
                    _ = doc.TryGetDeclarationText(path);
                    if (doc.GetGraphicalImplementationXml(path) is { } xml)
                    {
                        graphical++;
                        _ = GraphicalCodeRenderer.Render(xml);
                        if (!PlcFileEdit.Plan(doc, target, DeclarationEditor.Region.Implementation, xml, null).Unchanged)
                            failures.Add($"{file} {member.Name}: the stored body written back is not unchanged");
                    }
                    else if (doc.GetImplementationText(path) is { } st)
                    {
                        if (!PlcFileEdit.Plan(doc, target, DeclarationEditor.Region.Implementation, st, null).Unchanged)
                            failures.Add($"{file} {member.Name}: the stored text written back is not unchanged");
                        var copy = TcPlcObjectDocument.Load(file);
                        copy.SetImplementationText(st + "\n// x", path);
                        written++;
                        foreach (var other in copy.Members().Where(m => m.Name != member.Name && !m.Name.StartsWith(member.Name + ".", StringComparison.Ordinal)))
                        {
                            var p = other.Name.Split('.');
                            if (copy.GetImplementationText(p) != doc.GetImplementationText(p) || copy.GetGraphicalImplementationXml(p) != doc.GetGraphicalImplementationXml(p))
                                failures.Add($"{file} {member.Name}: writing it changed {other.Name}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    failures.Add($"{file} {member.Name}: {ex.GetType().Name}: {ex.Message}");
                }
            }
            if (!original.AsSpan().SequenceEqual(doc.RenderBytes()))
                failures.Add($"{file}: reading changed the document");
        }

        output.WriteLine($"{members} members, {graphical} graphical member bodies, {written} ST member writes checked.");
        Assert.True(members > 0, "No members found.");
        Assert.True(failures.Count == 0, string.Join("\n", failures.Take(30)));
    }

    /// <summary>Every graphical body of the corpus renders without an exception or a VIEW ERROR marker; prints what the views leave out.</summary>
    [LocalCorpusFact]
    public void Every_graphical_body_renders_without_error()
    {
        var root = Environment.GetEnvironmentVariable("TWINCAT_CORPUS_DIR")!;
        var files = Directory.EnumerateFiles(root, "*.TcPOU", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}") && !f.Contains("worktrees"));
        var failures = new List<string>();
        var fields = new Dictionary<string, int>(StringComparer.Ordinal);
        var (bodies, withFooter, longest) = (0, 0, 0);

        foreach (var file in files)
        {
            TcPlcObjectDocument doc;
            try { doc = TcPlcObjectDocument.Load(file); }
            catch (Exception ex) when (ex is System.Xml.XmlException or InvalidDataException) { continue; }
            if (doc.GetGraphicalImplementationXml() is not { } xml)
                continue;
            bodies++;
            try
            {
                var view = GraphicalCodeRenderer.RenderView(xml)!;
                longest = Math.Max(longest, view.Text.Length);
                if (view.Text.Contains("(* VIEW ERROR", StringComparison.Ordinal))
                    failures.Add($"{file}: {view.Text[view.Text.IndexOf("(* VIEW ERROR", StringComparison.Ordinal)..].Split('\n')[0]}");
                if (view.NotRenderedCount > 0)
                    withFooter++;
                foreach (var entry in view.NotRendered)
                {
                    var field = entry[(entry.IndexOf(" x ", StringComparison.Ordinal) + 3)..].Split('=')[0];
                    fields[field] = fields.GetValueOrDefault(field) + 1;
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{file}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        output.WriteLine($"{bodies} graphical bodies, {withFooter} with a NOT RENDERED footer, longest view {longest} characters.");
        foreach (var (field, count) in fields.OrderByDescending(f => f.Value))
            output.WriteLine($"  {count,6} {field}");
        Assert.True(bodies > 0, "No graphical bodies found.");
        Assert.True(failures.Count == 0, string.Join("\n", failures.Take(30)));
    }

    /// <summary>
    /// The write checks never refuse a stored body written back unchanged, or with only the first network's title
    /// changed: what TwinCAT stored is at worst an existing fault. Prints how often each rule finds one.
    /// </summary>
    [LocalCorpusFact]
    public void The_write_checks_accept_every_stored_body_and_an_unrelated_edit()
    {
        var root = Environment.GetEnvironmentVariable("TWINCAT_CORPUS_DIR")!;
        var files = Directory.EnumerateFiles(root, "*.TcPOU", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}") && !f.Contains("worktrees"));
        var failures = new List<string>();
        var rules = new Dictionary<string, int>(StringComparer.Ordinal);
        var bodies = 0;
        foreach (var file in files)
        {
            TcPlcObjectDocument doc;
            try { doc = TcPlcObjectDocument.Load(file); }
            catch (Exception ex) when (ex is System.Xml.XmlException or InvalidDataException) { continue; }
            if (doc.GetGraphicalImplementationXml() is not { } xml)
                continue;
            bodies++;
            try
            {
                var same = GraphicalWriteGuard.Check(xml, xml);
                if (same.Refusal is not null)
                    failures.Add($"{file}: unchanged: {same.Refusal.Split('\n')[0]}");
                // The same body as a new object or an import: what XAE stored must not be refused (SFC needs a stored chart).
                if (!xml.TrimStart().StartsWith("<SFC", StringComparison.Ordinal) && GraphicalWriteGuard.Check(null, xml).Refusal is { } fresh)
                    failures.Add($"{file}: as a new body: {fresh.Split('\n')[0]}");
                var kind = System.Xml.Linq.XElement.Parse(xml).Name.LocalName;
                var violations = kind == "CFC" ? CfcValidator.Validate(xml) : kind == "NWL" ? NwlValidator.Validate(xml) : [];
                foreach (var v in violations)
                    rules[v.Rule] = rules.GetValueOrDefault(v.Rule) + 1;
                if (kind == "NWL" && NwlNetworks.List(xml).Count > 0)
                {
                    var edited = BodyEdit.Apply(xml, r =>
                    {
                        if (BodyEdit.Networks(r)[0].Elements("v").FirstOrDefault(e => (string?)e.Attribute("n") == "Title") is { } title)
                            title.Value = "\"Edited\"";
                    });
                    var check = GraphicalWriteGuard.Check(xml, edited, new GraphicalEditScope("replace", 1));
                    if (check.Refusal is not null)
                        failures.Add($"{file}: title edit: {check.Refusal.Split('\n')[0]}");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{file}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        output.WriteLine($"{bodies} graphical bodies; existing faults by rule:");
        foreach (var (rule, count) in rules.OrderByDescending(r => r.Value))
            output.WriteLine($"  {count,6} {rule}");
        Assert.True(bodies > 0, "No graphical bodies found.");
        Assert.True(failures.Count == 0, string.Join("\n", failures.Take(30)));
    }
}
