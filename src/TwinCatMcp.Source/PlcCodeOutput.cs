namespace TwinCatMcp.Source;

/// <summary>How a code read is returned.</summary>
/// <param name="IncludeGraphicalXml">Return the XML of a graphical body (otherwise only its rendered view).</param>
/// <param name="Minify">Return graphical XML without layout whitespace.</param>
/// <param name="Network">Return one network of an FBD/LD body only (1-based number, title or label).</param>
/// <param name="ListNetworks">Also list the networks of an FBD/LD body.</param>
/// <param name="ToFile">Write declaration and implementation to files and return path, size and SHA-256 instead of the text.</param>
/// <param name="OutputDirectory">Directory for <paramref name="ToFile"/>; null for the temp folder.</param>
/// <param name="IncludeView">Return the rendered view of a graphical body.</param>
public sealed record CodeReadOptions(bool IncludeGraphicalXml = false, bool Minify = false, string? Network = null, bool ListNetworks = false,
    bool ToFile = false, string? OutputDirectory = null, bool IncludeView = true);

/// <summary>Code as a tool returns it after <see cref="CodeReadOptions"/> were applied.</summary>
/// <param name="ImplementationLength">Characters of the implementation as returned or written to the file.</param>
/// <param name="Network">The 1-based number of the network returned, when one was selected.</param>
/// <param name="NotRenderedCount">For a graphical body: how many stored values with a meaning the view does not show (listed in its NOT RENDERED footer).</param>
public sealed record ShapedCode(string? Declaration, string? Implementation, string? ImplementationView, IReadOnlyList<NwlNetworkInfo>? Networks,
    int? Network, CodeFileInfo? ImplementationFile, CodeFileInfo? DeclarationFile, int? ImplementationLength, int? NotRenderedCount = null);

/// <summary>
/// Applies the read options shared by the IDE-based and the file-based read tools: graphical XML only on request,
/// minified, cut down to one network, or written to a file so that a large diagram does not pass through the
/// agent's context.
/// </summary>
public static class PlcCodeOutput
{
    public static ShapedCode Shape(string objectName, string? declaration, string? implementation, CodeReadOptions options)
    {
        var graphical = GraphicalCodeRenderer.RootTag(implementation) is not null;
        var rendered = graphical ? GraphicalCodeRenderer.RenderView(implementation) : null;
        var text = implementation;
        int? network = null;
        var returnBody = !graphical || options.IncludeGraphicalXml || options.ToFile;

        if (!string.IsNullOrWhiteSpace(options.Network))
        {
            if (!NwlNetworks.IsNwl(implementation))
                throw new ArgumentException(implementation is null
                    ? "The object has no implementation, so there is no network to select."
                    : $"Only FBD/LD bodies have networks; this body is {GraphicalCodeRenderer.LanguageOf(implementation) ?? "ST"}.");
            network = NwlNetworks.ResolveIndex(implementation!, options.Network);
            text = NwlNetworks.Get(implementation!, options.Network, options.Minify);
            rendered = NwlNetworks.RenderNetworkView(implementation!, options.Network);
            returnBody = true;
        }
        else if (graphical && options.Minify && returnBody)
        {
            text = GraphicalXml.Minify(implementation!);
        }

        var networks = options.ListNetworks && NwlNetworks.IsNwl(implementation) ? NwlNetworks.List(implementation!) : null;
        if (!returnBody)
            text = null;

        CodeFileInfo? implementationFile = null, declarationFile = null;
        if (options.ToFile)
        {
            if (text is not null)
                implementationFile = ToolFilePaths.WriteOutput(options.OutputDirectory,
                    $"{objectName}{(network is { } n ? $"-network{n}" : "")}-implementation", graphical ? ".xml" : ".st", text);
            if (declaration is not null)
                declarationFile = ToolFilePaths.WriteOutput(options.OutputDirectory, $"{objectName}-declaration", ".txt", declaration);
        }

        return new ShapedCode(
            options.ToFile ? null : declaration,
            options.ToFile ? null : text,
            options.IncludeView ? rendered?.Text : null,
            networks, network, implementationFile, declarationFile, text?.Length, rendered?.NotRenderedCount);
    }
}
