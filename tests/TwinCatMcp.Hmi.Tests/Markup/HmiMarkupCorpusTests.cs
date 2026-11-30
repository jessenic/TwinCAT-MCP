using System.Text.Json;
using TwinCatMcp.Hmi.Markup;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.Markup;

/// <summary>Runs only when TWINCAT_MCP_HMI_CORPUS names a folder of real HMI projects.</summary>
public sealed class HmiCorpusFactAttribute : FactAttribute
{
    public const string Variable = "TWINCAT_MCP_HMI_CORPUS";

    public static string? Root => Environment.GetEnvironmentVariable(Variable);

    public HmiCorpusFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Root) || !Directory.Exists(Root))
            Skip = $"Set {Variable} to a folder with TwinCAT HMI projects to run the corpus test.";
    }
}

/// <summary>
/// Every page in real projects must survive Load/ToBytes byte-for-byte, and its triggers must parse. The corpus is
/// read-only: nothing is written back.
/// </summary>
public class HmiMarkupCorpusTests(ITestOutputHelper output)
{
    private static readonly string[] Extensions = [".view", ".content", ".usercontrol"];

    [HmiCorpusFact]
    public void EveryPageRoundTripsByteForByte()
    {
        var files = EnumeratePages(HmiCorpusFactAttribute.Root!).ToList();
        Assert.NotEmpty(files);

        var failures = new List<string>();
        int controls = 0, scriptBlocks = 0, triggers = 0, events = 0, actions = 0, bindings = 0, unclosed = 0, bom = 0, crlf = 0;
        var kinds = new Dictionary<HmiBindingKind, int>();
        var objectTypes = new Dictionary<string, int>();
        foreach (var file in files)
        {
            try
            {
                var bytes = File.ReadAllBytes(file);
                var document = HmiMarkupDocument.Load(file);
                if (!document.ToBytes().AsSpan().SequenceEqual(bytes))
                {
                    failures.Add($"{file}: bytes differ");
                    continue;
                }
                // Edits will be span replacements, so every span must cut exactly what it claims to.
                var spanError = document.Nodes.SelectMany(n => n.Attributes.Select(a => (Node: n, Attribute: a)))
                    .FirstOrDefault(p => p.Attribute.ValueSpan.Slice(document.Text) != p.Attribute.RawValue
                                         || (!p.Attribute.IsScriptBlock && p.Attribute.NameSpan.Slice(document.Text) != p.Attribute.Name)
                                         || p.Attribute.Span.Start < p.Node.Span.Start || p.Attribute.Span.End > p.Node.Span.End);
                if (spanError.Attribute is not null)
                {
                    failures.Add($"{file}: span of {spanError.Node.Id}.{spanError.Attribute.Name} does not match its text");
                    continue;
                }
                bom += document.HasBom ? 1 : 0;
                crlf += document.UsesCrLf ? 1 : 0;
                controls += document.Controls.Count;
                unclosed += document.Nodes.Count(n => n.EndTagSpan is null && n.TagName == "div");
                foreach (var attribute in document.Nodes.SelectMany(n => n.Attributes))
                {
                    scriptBlocks += attribute.IsScriptBlock ? 1 : 0;
                    foreach (var binding in HmiBindings.Extract(attribute.Value))
                    {
                        bindings++;
                        kinds[binding.Kind] = kinds.GetValueOrDefault(binding.Kind) + 1;
                    }
                    if (attribute.Name != HmiAttributeNames.Trigger)
                        continue;
                    triggers++;
                    var list = HmiTriggers.Parse(attribute.Value);
                    events += list.Events.Count;
                    foreach (var action in HmiTriggers.Flatten(list.Events.SelectMany(e => e.Actions)))
                    {
                        actions++;
                        objectTypes[action.ObjectType] = objectTypes.GetValueOrDefault(action.ObjectType) + 1;
                    }
                }
                _ = HmiOutline.Render(document);
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException or ArgumentException)
            {
                failures.Add($"{file}: {exception.GetType().Name}: {exception.Message}");
            }
        }

        output.WriteLine($"Pages: {files.Count} ({files.Count(f => f.EndsWith(".view", StringComparison.OrdinalIgnoreCase))} views, "
                         + $"{files.Count(f => f.EndsWith(".content", StringComparison.OrdinalIgnoreCase))} contents, "
                         + $"{files.Count(f => f.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase))} user controls); "
                         + $"round-trip OK: {files.Count - failures.Count}; BOM: {bom}; CRLF: {crlf}");
        output.WriteLine($"Controls: {controls}; script-block attributes: {scriptBlocks}; unclosed divs: {unclosed}");
        output.WriteLine($"Triggers: {triggers}; events: {events}; actions (nested included): {actions}");
        output.WriteLine("Action types: " + string.Join(", ", objectTypes.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}")));
        output.WriteLine($"Bindings in attribute values (nested included): {bindings}: " + string.Join(", ", kinds.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}")));
        foreach (var failure in failures)
            output.WriteLine("FAIL " + failure);
        Assert.Empty(failures);
    }

    [HmiCorpusFact]
    public void OutlineSizesOfTheLargestPages()
    {
        var sized = EnumeratePages(HmiCorpusFactAttribute.Root!)
            .Select(f => (File: f, Document: HmiMarkupDocument.Load(f)))
            .Select(p => (p.File, p.Document, Lines: HmiOutline.Render(p.Document).Count(c => c == '\n'), Chars: HmiOutline.Render(p.Document).Length))
            .ToList();
        foreach (var page in sized.Where(p => p.File.EndsWith(@"\Desktop.view", StringComparison.OrdinalIgnoreCase))
                     .Concat(sized.OrderByDescending(p => p.Lines).Take(5)))
        {
            output.WriteLine($"{page.File}: {page.Document.Text.Split('\n').Length} source lines, {page.Document.Text.Length} chars -> outline {page.Lines} lines, {page.Chars} chars; MaxDepth=2: {HmiOutline.Render(page.Document, new HmiOutlineOptions { MaxDepth = 2 }).Count(c => c == '\n')} lines");
        }
        output.WriteLine($"Pages over 80 outline lines: {sized.Count(p => p.Lines > 80)} of {sized.Count}");
        if (sized.FirstOrDefault(p => p.File.EndsWith(@"\Desktop.view", StringComparison.OrdinalIgnoreCase)).Document is { } desktop)
            output.WriteLine(HmiOutline.Render(desktop));
    }

    internal static IEnumerable<string> EnumeratePages(string root)
    {
        var pending = new Stack<string>([root]);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(directory).ToList();
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
            {
                continue;
            }
            foreach (var entry in entries.Order(StringComparer.OrdinalIgnoreCase))
            {
                if (Directory.Exists(entry))
                {
                    if (!HmiPaths.IsIgnoredDirectory(Path.GetFileName(entry)))
                        pending.Push(entry);
                }
                else if (Extensions.Contains(Path.GetExtension(entry), StringComparer.OrdinalIgnoreCase))
                {
                    yield return entry;
                }
            }
        }
    }
}
