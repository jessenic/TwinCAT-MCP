namespace TwinCatMcp.Source;

/// <summary>How a code read is returned.</summary>
/// <param name="IncludeGraphicalXml">Return the XML of a graphical body (otherwise only its rendered view).</param>
/// <param name="Minify">Return graphical XML without layout whitespace.</param>
/// <param name="Network">Return one network of an FBD/LD body only (1-based number, title or label).</param>
/// <param name="ListNetworks">Also list the networks of an FBD/LD body.</param>
/// <param name="ToFile">Write declaration and implementation to files and return path, size and SHA-256 instead of the text.</param>
/// <param name="OutputDirectory">Directory for <paramref name="ToFile"/>; null for the temp folder.</param>
/// <param name="IncludeView">Return the rendered view of a graphical body.</param>
/// <param name="InlineLargeBody">Return whole-body graphical XML inline even above <see cref="PlcCodeOutput.InlineLimit"/>.</param>
/// <param name="ListElements">Also list the elements of a graphical body with their Ids: FBD/LD (of the selected network only, when one is selected), CFC and SFC.</param>
public sealed record CodeReadOptions(bool IncludeGraphicalXml = false, bool Minify = false, string? Network = null, bool ListNetworks = false,
    bool ToFile = false, string? OutputDirectory = null, bool IncludeView = true, bool InlineLargeBody = false, bool ListElements = false);

/// <summary>Code as a tool returns it after <see cref="CodeReadOptions"/> were applied.</summary>
/// <param name="ImplementationLength">Characters of the implementation as returned or written to the file.</param>
/// <param name="Network">The 1-based number of the network returned, when one was selected.</param>
/// <param name="NotRenderedCount">For a graphical body: how many stored values with a meaning the view does not show (listed in its NOT RENDERED footer).</param>
/// <param name="Body">For a graphical body: hash, sizes and networks of the whole body.</param>
/// <param name="Notice">Why the XML was not returned inline, and how to get it.</param>
/// <param name="CfcElements">For a CFC body with ListElements: the elements with Ids, pins and execution numbers.</param>
/// <param name="SfcElements">For an SFC body with ListElements: the steps, transitions, branches, jumps and action associations with Ids.</param>
public sealed record ShapedCode(string? Declaration, string? Implementation, string? ImplementationView, IReadOnlyList<NwlNetworkInfo>? Networks,
    int? Network, CodeFileInfo? ImplementationFile, CodeFileInfo? DeclarationFile, int? ImplementationLength, int? NotRenderedCount = null,
    GraphicalBodyInfo? Body = null, string? Notice = null, IReadOnlyList<NwlElementInfo>? Elements = null,
    IReadOnlyList<CfcElementInfo>? CfcElements = null, IReadOnlyList<SfcElementInfo>? SfcElements = null);

/// <summary>
/// Applies the read options shared by the IDE-based and the file-based read tools: graphical XML only on request,
/// minified, cut down to one network, or written to a file so that a large diagram does not pass through the
/// agent's context.
/// </summary>
public static class PlcCodeOutput
{
    /// <summary>
    /// Whole-body graphical XML longer than this (in the form it would be returned) is not inlined unless asked for:
    /// the corpus median FBD/LD body is about 27,000 characters minified, the 90th percentile above 100,000.
    /// </summary>
    public const int InlineLimit = 50_000;

    public static ShapedCode Shape(string objectName, string? declaration, string? implementation, CodeReadOptions options)
    {
        var graphical = GraphicalCodeRenderer.RootTag(implementation) is not null;
        var rendered = graphical ? GraphicalCodeRenderer.RenderView(implementation) : null;
        var body = graphical ? GraphicalBodyInfo.Of(implementation) : null;
        var text = implementation;
        int? network = null;
        string? notice = null;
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

        // A large whole body inline costs the agent its context and is easily cut by the client; point to the
        // single-network and file variants instead, unless the caller asked for it anyway.
        if (graphical && returnBody && network is null && !options.ToFile && !options.InlineLargeBody && text is { Length: > InlineLimit })
        {
            notice = $"The body XML has {text.Length} characters{(options.Minify ? " minified" : "")}, more than the inline limit of {InlineLimit}, so Implementation is not returned. " +
                     (NwlNetworks.IsNwl(implementation)
                         ? $"Read one network with network='<number>' (Body.Networks lists {body?.NetworkCount} with their sizes), or "
                         : "") +
                     (options.Minify || body?.MinifiedChars is not { } m || m > InlineLimit ? "" : $"minifyGraphicalXml=true ({m} characters), or ") +
                     "toFile=true to get it as a file. inlineLargeBody=true returns it here anyway.";
            text = null;
            returnBody = false;
        }

        var networks = options.ListNetworks && NwlNetworks.IsNwl(implementation) ? NwlNetworks.List(implementation!) : null;
        var elements = options.ListElements && NwlNetworks.IsNwl(implementation) ? NwlEditor.ListElements(implementation!, options.Network) : null;
        var root = options.ListElements ? GraphicalBody.RootTagOf(implementation) : null;
        var cfcElements = root == "CFC" ? CfcEditor.ListElements(implementation!) : null;
        var sfcElements = root == "SFC" ? SfcEditor.ListElements(implementation!) : null;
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
            networks, network, implementationFile, declarationFile, text?.Length, rendered?.NotRenderedCount, body, notice, elements, cfcElements, sfcElements);
    }
}
