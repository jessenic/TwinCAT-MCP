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
