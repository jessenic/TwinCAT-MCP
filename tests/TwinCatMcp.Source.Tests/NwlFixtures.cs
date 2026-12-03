namespace TwinCatMcp.Source.Tests;

/// <summary>Small synthetic NWL (FBD/LD) archives in the shape TwinCAT stores, with neutral names.</summary>
internal static class NwlFixtures
{
    public static string Nwl(params string[] networks) =>
        """<NWL><XmlArchive><Data><o xml:space="preserve" t="NWLImplementationObject"><v n="NetworkListComment">""</v><v n="DefaultViewMode">"Fbd"</v>""" +
        $"""<l2 n="NetworkList" cet="Network">{string.Concat(networks)}</l2></o></Data></XmlArchive></NWL>""";

    public static string Network(string items, string title = "", string label = "") =>
        $"""<o><v n="Comment">""</v><v n="Title">"{title}"</v><v n="Label">"{label}"</v><v n="OutCommented">false</v><l2 n="NetworkItems">{items}</l2></o>""";

    public static string Operand(string name, int flags = 0) =>
        $"""<o t="BoxTreeOperand"><o n="Operand" t="Operand"><v n="Operand">"{name}"</v><o n="Flags" t="Flags"><v n="Flags">{flags}</v></o></o></o>""";

    /// <summary>An operator or function block box. <paramref name="inputFlags"/> null stores a null InputFlags.</summary>
    public static string Box(string type, string inputs, int[]? inputFlags = null, string[]? inputNames = null, string instance = "",
        string callType = "And", int boxFlags = 0, bool en = false, string id = "3L") =>
        $"""<o t="BoxTreeBox"><v n="BoxType">"{type}"</v><o n="Instance" t="Operand">{(instance.Length > 0 ? $"<v n=\"Operand\">\"{instance}\"</v>" : "<n n=\"Operand\" />")}</o>""" +
        """<o n="OutputItems" t="OutputItemList"><l2 n="OutputItems"><n /></l2></o>""" +
        $"""<o n="Flags" t="Flags"><v n="Flags">{boxFlags}</v></o>""" +
        (inputFlags is null ? """<n n="InputFlags" />""" : $"""<l2 n="InputFlags" cet="Flags">{string.Concat(inputFlags.Select(f => $"<o><v n=\"Flags\">{f}</v></o>"))}</l2>""") +
        $"""<l2 n="InputItems">{inputs}</l2>""" +
        $"""<o n="InputParam" t="ParamList"><l2 n="Names">{string.Concat((inputNames ?? []).Select(n => $"<v>{n}</v>"))}</l2></o>""" +
        """<o n="OutputParam" t="ParamList"><l2 n="Names"><v></v></l2></o>""" +
        $"""<v n="CallType" t="Operator">{callType}</v><v n="EN">{(en ? "true" : "false")}</v><v n="Id">{id}</v></o>""";

    /// <summary>target := value, with the coil/output flags (1 negated, 2 set, 3 reset).</summary>
    public static string Assign(string target, string value, int flags = 0) =>
        $"""<o t="BoxTreeAssign"><o n="OutputItems" t="OutputItemList"><l2 n="OutputItems" cet="Operand"><o><v n="Operand">"{target}"</v><o n="Flags" t="Flags"><v n="Flags">{flags}</v></o></o></l2></o>{value.Insert(2, " n=\"RValue\"")}</o>""";

    /// <summary>The definition of a shared rung condition (a demux with an input), a direct network item.</summary>
    public static string DemuxDefinition(int varId, string input) =>
        $"""<o t="BoxTreeDemux">{input.Insert(2, " n=\"Input\"")}<v n="VarId">{varId}</v></o>""";

    /// <summary>A reference to a shared rung condition defined earlier in the network.</summary>
    public static string DemuxReference(int varId) => $"""<o t="BoxTreeDemux"><n n="Input" /><v n="VarId">{varId}</v></o>""";

    private const string NodeFlags = """<o n="Flags" t="Flags"><v n="Extensible">false</v><v n="Fixed">true</v><v n="Flags">0</v></o>""";

    private static readonly Dictionary<string, string[]> Defaults = new()
    {
        ["NWLImplementationObject"] = ["""<v n="BranchCounter">0</v>""", """<v n="ValidIds">true</v>"""],
        ["Network"] = ["""<v n="Comment">""</v>""", """<l2 n="Connectors" />""", """<v n="FBDValid">false</v>""", """<v n="ILActive">false</v>""",
            """<l2 n="ILLines" />""", """<v n="ILValid">false</v>""", """<v n="Id">0L</v>""", """<v n="Label">""</v>""", """<v n="OutCommented">false</v>""",
            """<v n="Title">""</v>""", """<l2 n="NetworkItems" />"""],
        ["BoxTreeAssign"] = [NodeFlags, """<v n="Id">0L</v>"""],
        ["BoxTreeBox"] = ["""<v n="ContainsExtensibleInputs">false</v>""", """<v n="EN">false</v>""", """<v n="ENO">false</v>""", """<v n="Id">0L</v>""",
            """<n n="InputFlags" />""", """<n n="STSnippet" />""", """<v n="ProvidesSTSnippet">false</v>"""],
        ["BoxTreeDemux"] = ["""<v n="Id">0L</v>"""],
        ["BoxTreeOperand"] = ["""<v n="Id">0L</v>"""],
        ["Flags"] = ["""<v n="Extensible">false</v>""", """<v n="Fixed">true</v>""", """<v n="Flags">0</v>"""],
        ["Operand"] = ["""<v n="Address">""</v>""", """<v n="Boolean">false</v>""", """<v n="Comment">""</v>""", NodeFlags,
            """<v n="Id">0L</v>""", """<n n="Operand" />""", """<v n="SymbolComment">""</v>""", """<n n="Type" />"""],
    };

    /// <summary>
    /// The archive with every field TwinCAT stores (defaults where the short builders leave a field out), unique Ids,
    /// list typing as TwinCAT writes it and a TypeList from the catalog: a body that breaks no rule.
    /// </summary>
    public static string Complete(string xml)
    {
        var root = System.Xml.Linq.XElement.Parse(xml, System.Xml.Linq.LoadOptions.PreserveWhitespace);
        var data = root.Element("XmlArchive")!.Element("Data")!.Element("o")!;
        foreach (var o in data.DescendantsAndSelf("o").ToList())
        {
            var type = (string?)o.Attribute("t") ?? (string?)o.Parent?.Attribute("cet");
            if (type is null)
                continue;
            var names = o.Elements().Select(e => (string?)e.Attribute("n")).ToHashSet();
            foreach (var field in Defaults.GetValueOrDefault(type, []))
            {
                var element = System.Xml.Linq.XElement.Parse(field);
                if (!names.Contains((string)element.Attribute("n")!))
                    o.Add(element);
            }
            if (type == "Operand")
            {
                var output = o.Parent is { Name.LocalName: "l2" } list && (string?)list.Attribute("n") == "OutputItems";
                if (!names.Contains("IsInstance"))
                    o.Add(new System.Xml.Linq.XElement("v", new System.Xml.Linq.XAttribute("n", "IsInstance"), (string?)o.Attribute("n") == "Instance" ? "true" : "false"));
                if (!names.Contains("LValue"))
                    o.Add(new System.Xml.Linq.XElement("v", new System.Xml.Linq.XAttribute("n", "LValue"), output ? "true" : "false"));
            }
            if (type == "BoxTreeBox" && o.Elements().FirstOrDefault(e => (string?)e.Attribute("n") == "CallType") is { } callType && callType.Attribute("t") is null)
                callType.SetAttributeValue("t", "Operator");
            foreach (var param in o.Elements("o").Where(e => (string?)e.Attribute("t") == "ParamList"))
            {
                var count = param.Elements("l2").FirstOrDefault(e => (string?)e.Attribute("n") == "Names")?.Elements().Count() ?? 0;
                if (param.Elements("l2").All(e => (string?)e.Attribute("n") != "Types"))
                    param.Add(new System.Xml.Linq.XElement("l2", new System.Xml.Linq.XAttribute("n", "Types"),
                        Enumerable.Range(0, count).Select(_ => new System.Xml.Linq.XElement("v", "BOOL"))));
            }
        }
        var next = 1;
        foreach (var id in data.Descendants("v").Where(v => (string?)v.Attribute("n") == "Id"))
            id.Value = $"{next++}L";
        if (root.Element("XmlArchive")!.Element("TypeList") is null)
            root.Element("XmlArchive")!.Add(new System.Xml.Linq.XElement("TypeList"));
        // A body with no stored version: the validator's repairs give the list typing and the TypeList.
        return NwlValidator.Check(null, GraphicalXml.Serialize(root)).Body;
    }

    /// <summary>The same archive the way XAE stores it: indented, CRLF line ends, empty leaves kept empty.</summary>
    public static string Indent(string xml)
    {
        var root = System.Xml.Linq.XElement.Parse(xml, System.Xml.Linq.LoadOptions.PreserveWhitespace);
        void Walk(System.Xml.Linq.XElement e, int depth)
        {
            if (!e.HasElements) return;
            foreach (var child in e.Elements().ToList())
            {
                child.AddBeforeSelf(new System.Xml.Linq.XText("\r\n" + new string(' ', 2 * (depth + 1))));
                Walk(child, depth + 1);
            }
            e.Add(new System.Xml.Linq.XText("\r\n" + new string(' ', 2 * depth)));
        }
        Walk(root, 0);
        return root.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
    }
}
