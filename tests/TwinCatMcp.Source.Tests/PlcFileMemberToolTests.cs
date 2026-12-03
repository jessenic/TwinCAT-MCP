using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Safety;
using TwinCatMcp.Source.Models;
using Xunit;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// The file tools address members (FB_Sample.M_Calc, FB_Sample.P_Value.Get, SFC transitions), list, read, render and
/// search them, refuse a write when the file changed since it was read (Conflict), and write graphical bodies through
/// the same checks as the IDE tools, changing only the one element in the file.
/// </summary>
public sealed class PlcFileMemberToolTests : IDisposable
{
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];
    private static readonly string GraphicalFolder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical", "3.1.4026.27");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"twincat-mcp-members-{Guid.NewGuid():N}");
    private readonly string _auditDir = Path.Combine(Path.GetTempPath(), $"twincat-mcp-members-audit-{Guid.NewGuid():N}");
    private readonly PlcProjectIndex _index;
    private readonly SafetyGate _safety;

    public PlcFileMemberToolTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_auditDir);
        Write("FB_Sample.TcPOU", FbSample(), bom: true);
        Write("PRG_Seq.TcPOU", SfcProgram(), bom: false);
        Write("GVL_Main.TcGVL", Gvl, bom: false);
        Write("PRG_Chart.TcPOU", CfcProgram(), bom: false);
        _index = new PlcProjectIndex(_root);
        _safety = new SafetyGate(Options.Create(new SafetyOptions()),
            new OperationAuditLog(Path.Combine(_auditDir, "audit.log"), NullLogger<OperationAuditLog>.Instance));
    }

    public void Dispose()
    {
        _index.Dispose();
        foreach (var dir in new[] { _root, _auditDir })
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
    }

    // ---- fixtures -----------------------------------------------------------------------------------------------

    private static string FbdBody() => File.ReadAllText(Path.Combine(GraphicalFolder, "fbd-jump-label-return-eneno.xml"));
    private static string SfcBody() => File.ReadAllText(Path.Combine(GraphicalFolder, "sfc-step-transition-jump.xml"));

    /// <summary>
    /// A function block, CRLF, with the hard cases for byte fidelity: a declaration stored as two CDATA sections (its
    /// text contains "]]>"), a character reference between two CDATA sections, a lone LF inside a CRLF file,
    /// non-ASCII text, and an action in FBD whose network comment holds a lone LF, a character reference and
    /// non-ASCII text.
    /// </summary>
    private static string FbSample()
    {
        var fbd = FbdBody();
        const string emptyComment = "<v n=\"Comment\">\"\"</v>";
        var at = fbd.IndexOf(emptyComment, StringComparison.Ordinal);
        fbd = fbd[..at] + "<v n=\"Comment\">\"Zeile 1\nZeile 2&#xD;\r\nGrüße °C µs\"</v>" + fbd[(at + emptyComment.Length)..];
        return
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
            "<TcPlcObject Version=\"1.1.0.1\" ProductVersion=\"3.1.4026.27\">\r\n" +
            "  <POU Name=\"FB_Sample\" Id=\"{0a1b2c3d-0000-4000-8000-000000000001}\" SpecialFunc=\"None\">\r\n" +
            "    <Declaration><![CDATA[FUNCTION_BLOCK FB_Sample\r\nVAR\r\n\taGrid : ARRAY[0..1, 0..1] OF INT;\r\n\tbHigh : BOOL := aGrid[0, aIdx[1]]]]><![CDATA[> 0; // Temperatur °C\r\n\tbA, bB, bC, bD, bOut1 : BOOL;\r\n\tfbT : TON;\r\nEND_VAR\r\n]]></Declaration>\r\n" +
            "    <Implementation>\r\n" +
            "      <ST><![CDATA[M_Calc(nIn := 1);\r\n]]></ST>\r\n" +
            "    </Implementation>\r\n" +
            "    <Action Name=\"ActStart\" Id=\"{0a1b2c3d-0000-4000-8000-000000000002}\">\r\n" +
            "      <Implementation>\r\n" +
            "        <ST><![CDATA[bHigh := TRUE;\n(* Größe *)]]>&#xD;<![CDATA[(* second part *)]]></ST>\r\n" +
            "      </Implementation>\r\n" +
            "    </Action>\r\n" +
            "    <Action Name=\"ActFbd\" Id=\"{0a1b2c3d-0000-4000-8000-000000000006}\">\r\n" +
            "      <Implementation>\r\n" +
            "        " + fbd + "\r\n" +
            "      </Implementation>\r\n" +
            "    </Action>\r\n" +
            "    <Method Name=\"M_Calc\" Id=\"{0a1b2c3d-0000-4000-8000-000000000003}\">\r\n" +
            "      <Declaration><![CDATA[METHOD M_Calc : INT\r\nVAR_INPUT\r\n\tnIn : INT;\r\nEND_VAR\r\n]]></Declaration>\r\n" +
            "      <Implementation>\r\n" +
            "        <ST><![CDATA[M_Calc := nIn * 2; // Faktor ä\r\n]]></ST>\r\n" +
            "      </Implementation>\r\n" +
            "    </Method>\r\n" +
            "    <Property Name=\"P_Value\" Id=\"{0a1b2c3d-0000-4000-8000-000000000004}\">\r\n" +
            "      <Declaration><![CDATA[PROPERTY P_Value : INT]]></Declaration>\r\n" +
            "      <Get Name=\"Get\" Id=\"{0a1b2c3d-0000-4000-8000-000000000005}\">\r\n" +
            "        <Declaration><![CDATA[VAR\r\nEND_VAR\r\n]]></Declaration>\r\n" +
            "        <Implementation>\r\n" +
            "          <ST><![CDATA[P_Value := aGrid[0, 0];\r\n]]></ST>\r\n" +
            "        </Implementation>\r\n" +
            "      </Get>\r\n" +
            "      <Set Name=\"Set\" Id=\"{0a1b2c3d-0000-4000-8000-000000000007}\">\r\n" +
            "        <Declaration><![CDATA[VAR\r\nEND_VAR\r\n]]></Declaration>\r\n" +
            "        <Implementation>\r\n" +
            "          <ST><![CDATA[aGrid[0, 0] := P_Value;\r\n]]></ST>\r\n" +
            "        </Implementation>\r\n" +
            "      </Set>\r\n" +
            "    </Property>\r\n" +
            "    <LineIds Name=\"FB_Sample\">\r\n" +
            "      <LineId Id=\"2\" Count=\"1\" />\r\n" +
            "    </LineIds>\r\n" +
            "    <LineIds Name=\"FB_Sample.M_Calc\">\r\n" +
            "      <LineId Id=\"2\" Count=\"1\" />\r\n" +
            "    </LineIds>\r\n" +
            "  </POU>\r\n" +
            "</TcPlcObject>\r\n";
    }

    /// <summary>An SFC program with a transition and an action as members.</summary>
    private static string SfcProgram() =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
        "<TcPlcObject Version=\"1.1.0.1\" ProductVersion=\"3.1.4026.27\">\n" +
        "  <POU Name=\"PRG_Seq\" Id=\"{0a1b2c3d-0000-4000-8000-000000000010}\" SpecialFunc=\"None\">\n" +
        "    <Declaration><![CDATA[PROGRAM PRG_Seq\nVAR\n\tbGo : BOOL;\n\tnCount : INT;\nEND_VAR\n]]></Declaration>\n" +
        "    <Implementation>\n" +
        "      " + SfcBody() + "\n" +
        "    </Implementation>\n" +
        "    <Action Name=\"ActRun\" Id=\"{0a1b2c3d-0000-4000-8000-000000000011}\">\n" +
        "      <Implementation>\n" +
        "        <ST><![CDATA[nCount := nCount + 1;\n]]></ST>\n" +
        "      </Implementation>\n" +
        "    </Action>\n" +
        "    <Transition Name=\"T_Done\" Id=\"{0a1b2c3d-0000-4000-8000-000000000012}\">\n" +
        "      <Implementation>\n" +
        "        <ST><![CDATA[T_Done := nCount > 10 AND bGo;\n]]></ST>\n" +
        "      </Implementation>\n" +
        "    </Transition>\n" +
        "  </POU>\n" +
        "</TcPlcObject>\n";

    private static string CfcProgram() =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
        "<TcPlcObject Version=\"1.1.0.1\" ProductVersion=\"3.1.4026.27\">\n" +
        "  <POU Name=\"PRG_Chart\" Id=\"{0a1b2c3d-0000-4000-8000-000000000030}\" SpecialFunc=\"None\">\n" +
        "    <Declaration><![CDATA[PROGRAM PRG_Chart\nVAR\n\tbA : BOOL;\n\tbB : BOOL;\n\tbOut : BOOL;\nEND_VAR\n]]></Declaration>\n" +
        "    <Implementation>\n" +
        "      " + File.ReadAllText(Path.Combine(GraphicalFolder, "cfc-elements.xml")) + "\n" +
        "    </Implementation>\n" +
        "  </POU>\n" +
        "</TcPlcObject>\n";

    private const string Gvl =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
        "<TcPlcObject Version=\"1.1.0.1\">\n" +
        "  <GVL Name=\"GVL_Main\" Id=\"{0a1b2c3d-0000-4000-8000-000000000020}\">\n" +
        "    <Declaration><![CDATA[VAR_GLOBAL\n\tnCount : INT;\nEND_VAR\n]]></Declaration>\n" +
        "  </GVL>\n" +
        "</TcPlcObject>\n";

    private string Write(string name, string text, bool bom)
    {
        var path = Path.Combine(_root, name);
        var body = new UTF8Encoding(false).GetBytes(text);
        File.WriteAllBytes(path, bom ? [.. Bom, .. body] : body);
        return path;
    }

    private string PathOf(string name) => Path.Combine(_root, name);

    private static string Utf8(byte[] bytes) => new UTF8Encoding(false).GetString(bytes.AsSpan().StartsWith(Bom) ? bytes[3..] : bytes);

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private Task<EditResult> WriteImplementation(string target, string text, bool dryRun = false, string? expected = null, int? allowRemoval = null, IOpenDocumentCloser? closer = null)
        => SourceTools.WriteAsync(_index, _safety, closer ?? new NoTabs(), target, PlcObjectKind.Pou, DeclarationEditor.Region.Implementation, text, dryRun, expected, allowRemoval, default);

    private Task<EditResult> WriteDeclaration(string target, string text, bool dryRun = false, string? expected = null, IOpenDocumentCloser? closer = null)
        => SourceTools.WriteAsync(_index, _safety, closer ?? new NoTabs(), target, null, DeclarationEditor.Region.Declaration, text, dryRun, expected, null, default);

    private sealed class NoTabs : IOpenDocumentCloser
    {
        public int Calls;
        public Task<string?> CloseIfOpenAsync(string path, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<string?>(null);
        }
    }

    /// <summary>Plays an XAE tab with unsaved edits: closing it saves them to the file.</summary>
    private sealed class SavingTab(Func<string, string> edit) : IOpenDocumentCloser
    {
        public Task<string?> CloseIfOpenAsync(string path, CancellationToken ct)
        {
            var bytes = File.ReadAllBytes(path);
            var bom = bytes.AsSpan().StartsWith(Bom);
            var text = edit(Utf8(bytes));
            var body = new UTF8Encoding(false).GetBytes(text);
            File.WriteAllBytes(path, bom ? [.. Bom, .. body] : body);
            return Task.FromResult<string?>($"Saved and closed '{Path.GetFileName(path)}' in XAE before writing it (unsaved edits are kept).");
        }
    }

    // ---- list and index -----------------------------------------------------------------------------------------

    [Fact]
    public void The_index_lists_every_member_with_kind_guid_and_language()
    {
        var fb = Assert.Single(_index.Find("FB_Sample"));
        var members = fb.Members!.Select(m => $"{m.Name}|{m.Kind}|{m.ImplementationLanguage}").ToList();
        Assert.Equal(["ActStart|Action|ST", "ActFbd|Action|FBD", "M_Calc|Method|ST", "P_Value|Property|", "P_Value.Get|Get|ST", "P_Value.Set|Set|ST"], members);
        Assert.Equal("{0a1b2c3d-0000-4000-8000-000000000003}", fb.Members!.Single(m => m.Name == "M_Calc").Guid);

        var seq = Assert.Single(_index.Find("PRG_Seq"));
        Assert.Equal(["ActRun|Action", "T_Done|Transition"], seq.Members!.Select(m => $"{m.Name}|{m.Kind}"));
        Assert.Null(Assert.Single(_index.Find("GVL_Main")).Members);
    }

    [Fact]
    public void List_tool_shows_members_and_matches_member_addresses()
    {
        var all = Json(SourceTools.ListPlcObjects(_index));
        var fb = all.EnumerateArray().Single(o => o.GetProperty("Name").GetString() == "FB_Sample");
        Assert.Equal(6, fb.GetProperty("Members").GetArrayLength());

        var byMember = Json(SourceTools.ListPlcObjects(_index, namePattern: "T_Done"));
        Assert.Equal("PRG_Seq", Assert.Single(byMember.EnumerateArray()).GetProperty("Name").GetString());

        var compact = Json(SourceTools.ListPlcObjects(_index, includeMembers: false));
        Assert.All(compact.EnumerateArray(), o => Assert.Equal(JsonValueKind.Null, o.GetProperty("Members").ValueKind));
    }

    // ---- read ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_method_is_read_by_address_with_its_own_declaration_and_body()
    {
        var read = Json(SourceTools.ReadPouSource(_index, "FB_Sample.M_Calc"));

        Assert.Equal("FB_Sample.M_Calc", read.GetProperty("Name").GetString());
        Assert.Equal("M_Calc", read.GetProperty("Member").GetString());
        Assert.Equal("Method", read.GetProperty("MemberKind").GetString());
        Assert.Equal("{0a1b2c3d-0000-4000-8000-000000000003}", read.GetProperty("Guid").GetString());
        Assert.StartsWith("METHOD M_Calc : INT", read.GetProperty("Declaration").GetString());
        Assert.Equal("M_Calc := nIn * 2; // Faktor ä\n", read.GetProperty("Implementation").GetString());
        Assert.Equal("ST", read.GetProperty("ImplementationLanguage").GetString());
        Assert.Equal(TcPlcObjectDocument.HashFile(PathOf("FB_Sample.TcPOU")), read.GetProperty("FileSha256").GetString());
    }

    [Fact]
    public void Accessors_actions_and_transitions_are_read_and_names_are_case_insensitive()
    {
        var get = Json(SourceTools.ReadPouSource(_index, "fb_sample.p_value.get"));
        Assert.Equal("FB_Sample.P_Value.Get", get.GetProperty("Name").GetString());
        Assert.Equal("P_Value := aGrid[0, 0];\n", get.GetProperty("Implementation").GetString());

        var action = Json(SourceTools.ReadPouSource(_index, "FB_Sample.ActStart"));
        Assert.Equal(JsonValueKind.Null, action.GetProperty("Declaration").ValueKind);
        Assert.Equal("bHigh := TRUE;\n(* Größe *)\r(* second part *)", action.GetProperty("Implementation").GetString());

        var transition = Json(SourceTools.ReadPouSource(_index, "PRG_Seq.T_Done"));
        Assert.Equal("Transition", transition.GetProperty("MemberKind").GetString());
        Assert.Contains("nCount > 10", transition.GetProperty("Implementation").GetString());
    }

    [Fact]
    public void A_member_is_found_by_its_guid()
    {
        var read = Json(SourceTools.ReadPouSource(_index, "{0a1b2c3d-0000-4000-8000-000000000012}"));
        Assert.Equal("PRG_Seq.T_Done", read.GetProperty("Name").GetString());
    }

    [Fact]
    public void An_object_read_lists_its_members_and_a_missing_member_names_the_existing_ones()
    {
        var read = Json(SourceTools.ReadPouSource(_index, "FB_Sample"));
        Assert.Equal(6, read.GetProperty("Members").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, read.GetProperty("Member").ValueKind);

        var ex = Assert.Throws<InvalidOperationException>(() => SourceTools.ReadPouSource(_index, "FB_Sample.M_Missing"));
        Assert.Contains("M_Calc", ex.Message);
        Assert.Contains("P_Value.Get", ex.Message);
        Assert.Throws<InvalidOperationException>(() => SourceTools.ReadPouSource(_index, "FB_Sample..Get"));
    }

    [Fact]
    public void A_graphical_member_is_rendered()
    {
        var read = Json(SourceTools.ReadPouSource(_index, "FB_Sample.ActFbd"));
        Assert.Equal("FBD", read.GetProperty("ImplementationLanguage").GetString());
        Assert.Contains("JMP lblSkip", read.GetProperty("ImplementationView").GetString());
        Assert.Equal(JsonValueKind.Null, read.GetProperty("Implementation").ValueKind);
        Assert.Equal(64, read.GetProperty("Body").GetProperty("BodyHash").GetString()!.Length);

        var xml = Json(SourceTools.ReadPouSource(_index, "FB_Sample.ActFbd", includeGraphicalXml: true)).GetProperty("Implementation").GetString();
        Assert.Equal(TcPlcObjectDocument.Load(PathOf("FB_Sample.TcPOU")).GetGraphicalImplementationXml(["ActFbd"]), xml);
    }

    // ---- search -------------------------------------------------------------------------------------------------

    [Fact]
    public void Search_finds_text_in_members_and_in_rendered_member_diagrams()
    {
        var hits = Json(SourceTools.SearchPlcSource(_index, "nIn")).EnumerateArray().ToList();
        Assert.Contains(hits, h => h.GetProperty("Name").GetString() == "FB_Sample.M_Calc" && h.GetProperty("Region").GetString() == "Declaration"
                                   && h.GetProperty("MemberKind").GetString() == "Method");
        Assert.Contains(hits, h => h.GetProperty("Name").GetString() == "FB_Sample.M_Calc" && h.GetProperty("Region").GetString() == "Implementation");
        Assert.Contains(hits, h => h.GetProperty("Name").GetString() == "FB_Sample" && h.GetProperty("Region").GetString() == "Implementation");

        var transition = Json(SourceTools.SearchPlcSource(_index, "nCount > 10")).EnumerateArray().Single();
        Assert.Equal("PRG_Seq.T_Done", transition.GetProperty("Name").GetString());

        var diagram = Json(SourceTools.SearchPlcSource(_index, "lblSkip")).EnumerateArray().ToList();
        Assert.Contains(diagram, h => h.GetProperty("Name").GetString() == "FB_Sample.ActFbd" && h.GetProperty("Region").GetString() == "ImplementationView");

        var accessor = Json(SourceTools.SearchPlcSource(_index, "aGrid[0, 0] := P_Value")).EnumerateArray().Single();
        Assert.Equal("FB_Sample.P_Value.Set", accessor.GetProperty("Name").GetString());
        Assert.Equal("Set", accessor.GetProperty("MemberKind").GetString());
    }

    // ---- ST member writes and byte fidelity -----------------------------------------------------------------------

    [Fact]
    public async Task A_method_body_write_changes_only_that_element()
    {
        var path = PathOf("FB_Sample.TcPOU");
        var before = File.ReadAllBytes(path);
        var beforeText = Utf8(before);

        var result = await WriteImplementation("FB_Sample.M_Calc", "M_Calc := nIn * 3; // Faktor ö\n");

        Assert.True(result.Applied);
        Assert.True(result.Verified);
        Assert.Equal("FB_Sample.M_Calc", result.Target);
        Assert.Equal(TcPlcObjectDocument.Sha256(before), result.FileSha256Before);
        var after = File.ReadAllBytes(path);
        Assert.Equal(TcPlcObjectDocument.Sha256(after), result.FileSha256After);
        Assert.True(after.AsSpan().StartsWith(Bom));
        Assert.Equal(beforeText.Replace("<![CDATA[M_Calc := nIn * 2; // Faktor ä\r\n]]>", "<![CDATA[M_Calc := nIn * 3; // Faktor ö\r\n]]>"), Utf8(after));
    }

    [Fact]
    public async Task Accessor_and_transition_writes_keep_every_other_byte()
    {
        var fbPath = PathOf("FB_Sample.TcPOU");
        var fbBefore = Utf8(File.ReadAllBytes(fbPath));
        var get = await WriteImplementation("FB_Sample.P_Value.Get", "P_Value := aGrid[1, 1];\r\n");
        Assert.True(get.Verified);
        Assert.Equal(fbBefore.Replace("<![CDATA[P_Value := aGrid[0, 0];\r\n]]>", "<![CDATA[P_Value := aGrid[1, 1];\r\n]]>"), Utf8(File.ReadAllBytes(fbPath)));

        var seqPath = PathOf("PRG_Seq.TcPOU");
        var seqBefore = File.ReadAllText(seqPath);
        // The wrapper is LF and the captured SFC body CRLF: the new text gets the line end the file uses most.
        var eol = TcPlcObjectDocument.Load(seqPath).LineEnding;
        var transition = await WriteImplementation("PRG_Seq.T_Done", "T_Done := nCount > 20 AND bGo;\n");
        Assert.True(transition.Verified);
        Assert.Equal(seqBefore.Replace("nCount > 10 AND bGo;\n", "nCount > 20 AND bGo;" + eol), File.ReadAllText(seqPath));

        // An LF-only file keeps LF.
        var gvl = Json(SourceTools.ReadPouSource(_index, "GVL_Main"));
        var gvlPath = PathOf("GVL_Main.TcGVL");
        var gvlResult = await WriteDeclaration("GVL_Main", "VAR_GLOBAL\r\n\tnCount : DINT;\r\nEND_VAR\r\n", expected: gvl.GetProperty("FileSha256").GetString());
        Assert.True(gvlResult.Verified);
        Assert.Equal(Gvl.Replace("nCount : INT;", "nCount : DINT;"), File.ReadAllText(gvlPath));
    }

    [Fact]
    public async Task A_method_declaration_write_keeps_the_split_cdata_and_character_references_elsewhere()
    {
        var path = PathOf("FB_Sample.TcPOU");
        var before = Utf8(File.ReadAllBytes(path));

        var result = await WriteDeclaration("FB_Sample.M_Calc", "METHOD M_Calc : DINT\nVAR_INPUT\n\tnIn : INT;\nEND_VAR\n");

        Assert.True(result.Verified);
        var after = Utf8(File.ReadAllBytes(path));
        Assert.Equal(before.Replace("METHOD M_Calc : INT\r\n", "METHOD M_Calc : DINT\r\n"), after);
        Assert.Contains("aIdx[1]]]]><![CDATA[> 0; // Temperatur °C", after);
        Assert.Contains("(* Größe *)]]>&#xD;<![CDATA[(* second part *)]]>", after);
        Assert.Contains("bHigh := TRUE;\n(* Größe *)", after);
    }

    [Fact]
    public async Task An_object_declaration_with_split_cdata_is_replaced_whole_and_members_stay()
    {
        var path = PathOf("FB_Sample.TcPOU");
        var before = Utf8(File.ReadAllBytes(path));
        var declaration = TcPlcObjectDocument.Load(path).GetDeclarationText();
        Assert.Contains("aIdx[1]]> 0;", declaration);

        var result = await WriteDeclaration("FB_Sample", declaration.Replace("aIdx[1]]> 0;", "aIdx[1]]> 1;"));

        Assert.True(result.Verified);
        Assert.Equal(before.Replace("aIdx[1]]]]><![CDATA[> 0;", "aIdx[1]]]]><![CDATA[> 1;"), Utf8(File.ReadAllBytes(path)));
    }

    [Fact]
    public async Task An_action_has_no_declaration_to_write_and_a_property_has_no_body()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => WriteDeclaration("FB_Sample.ActStart", "VAR END_VAR"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => WriteImplementation("FB_Sample.P_Value", "x := 1;"));
    }

    // ---- stale-file check ---------------------------------------------------------------------------------------

    [Fact]
    public async Task A_stale_expected_hash_is_a_conflict_and_nothing_is_written()
    {
        var path = PathOf("FB_Sample.TcPOU");
        var read = Json(SourceTools.ReadPouSource(_index, "FB_Sample.M_Calc"));
        var hash = read.GetProperty("FileSha256").GetString()!;
        // Someone else changes the file after the read.
        File.WriteAllBytes(path, [.. File.ReadAllBytes(path), .. "\r\n"u8.ToArray()]);
        var changed = File.ReadAllBytes(path);
        var tabs = new NoTabs();

        var result = await WriteImplementation("FB_Sample.M_Calc", "M_Calc := 0;\r\n", expected: hash, closer: tabs);

        Assert.True(result.Conflict);
        Assert.False(result.Applied);
        Assert.Equal(TcPlcObjectDocument.Sha256(changed), result.CurrentFileSha256);
        Assert.Contains("changed since it was read", result.Error);
        Assert.Equal(changed, File.ReadAllBytes(path));
        Assert.Equal(0, tabs.Calls);    // XAE is not touched

        var fresh = await WriteImplementation("FB_Sample.M_Calc", "M_Calc := 0;\r\n", expected: TcPlcObjectDocument.Sha256(changed));
        Assert.True(fresh.Verified);
    }

    [Fact]
    public async Task A_tab_that_saves_unsaved_edits_on_close_makes_the_write_a_conflict()
    {
        var path = PathOf("FB_Sample.TcPOU");
        var tab = new SavingTab(text => text.Replace("nIn * 2", "nIn * 5"));

        var result = await WriteImplementation("FB_Sample.M_Calc", "M_Calc := 0;\r\n", closer: tab);

        Assert.True(result.Conflict);
        Assert.Contains("saved changes", result.Error);
        Assert.Contains(result.Warnings, w => w.StartsWith("Saved and closed", StringComparison.Ordinal));
        Assert.Contains("nIn * 5", File.ReadAllText(path));    // the tab's edits are on disk, the write is not
        Assert.DoesNotContain("M_Calc := 0;", File.ReadAllText(path));
    }

    [Fact]
    public void Save_refuses_when_the_file_changed_after_load()
    {
        var path = PathOf("PRG_Seq.TcPOU");
        var doc = TcPlcObjectDocument.Load(path);
        var loaded = doc.FileSha256;
        doc.SetImplementationText("nCount := 0;\n", ["ActRun"]);
        File.AppendAllText(path, "\n");
        var changed = File.ReadAllBytes(path);

        var ex = Assert.Throws<PlcFileChangedException>(() => doc.Save(expectedFileSha256: loaded));
        Assert.Equal(TcPlcObjectDocument.Sha256(changed), ex.CurrentSha256);
        Assert.Equal(changed, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task A_dry_run_reports_both_hashes_and_writes_nothing()
    {
        var path = PathOf("FB_Sample.TcPOU");
        var before = File.ReadAllBytes(path);
        var tabs = new NoTabs();

        var result = await WriteImplementation("FB_Sample.M_Calc", "M_Calc := 7;\r\n", dryRun: true, closer: tabs);

        Assert.True(result.Changed);
        Assert.False(result.Applied);
        Assert.NotNull(result.DiffPreview);
        Assert.Equal(TcPlcObjectDocument.Sha256(before), result.FileSha256Before);
        Assert.NotEqual(result.FileSha256Before, result.FileSha256After);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(0, tabs.Calls);

        var real = await WriteImplementation("FB_Sample.M_Calc", "M_Calc := 7;\r\n");
        Assert.Equal(result.FileSha256After, real.FileSha256After);
    }

    // ---- graphical writes through the file tools -----------------------------------------------------------------

    private static string StoredBody(string path, params string[] member) => TcPlcObjectDocument.Load(path).GetGraphicalImplementationXml(member)!;

    /// <summary>
    /// The file tools use the build the TwinCAT project pins: a new FB output with a null name is refused on 3.1.4024
    /// and when no pin is found (docs/GRAPHICAL_PROBES.md, section 14), and only noted on 3.1.4026.
    /// </summary>
    [Fact]
    public async Task A_null_named_fb_output_follows_the_build_the_project_pins()
    {
        var edited = NwlBuildRuleTests.WithNullName(StoredBody(PathOf("FB_Sample.TcPOU"), "ActFbd"));
        var unknown = await WriteImplementation("FB_Sample.ActFbd", edited, dryRun: true);
        Assert.Contains("not known", unknown.Error);

        var project = Path.Combine(_root, "Scratch.tsproj");
        File.WriteAllText(project, "<?xml version=\"1.0\"?><TcSmProject TcSmVersion=\"1.0\" TcVersion=\"3.1.4024.78\" TcVersionFixed=\"true\"><Project /></TcSmProject>");
        var on4024 = await WriteImplementation("FB_Sample.ActFbd", edited, dryRun: true);
        Assert.Contains("null name", on4024.Error);
        Assert.DoesNotContain("not known", on4024.Error);

        File.WriteAllText(project, "<?xml version=\"1.0\"?><TcSmProject TcSmVersion=\"1.0\" TcVersion=\"3.1.4026.27\" TcVersionFixed=\"true\"><Project /></TcSmProject>");
        var on4026 = await WriteImplementation("FB_Sample.ActFbd", edited, dryRun: true);
        Assert.Null(on4026.Error);
        Assert.Contains(on4026.Warnings, w => w.Contains("null name"));
    }

    [Fact]
    public async Task Writing_the_stored_graphical_body_back_changes_nothing()
    {
        var path = PathOf("FB_Sample.TcPOU");
        var before = File.ReadAllBytes(path);

        var result = await WriteImplementation("FB_Sample.ActFbd", StoredBody(path, "ActFbd"));

        Assert.False(result.Changed);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task A_graphical_member_write_replaces_only_the_body_and_keeps_its_other_bytes()
    {
        var path = PathOf("FB_Sample.TcPOU");
        var before = Utf8(File.ReadAllBytes(path));
        var stored = StoredBody(path, "ActFbd");
        var edited = stored.Replace("<v n=\"Operand\">\"bB\"</v>", "<v n=\"Operand\">\"bD\"</v>");
        Assert.NotEqual(stored, edited);

        var result = await WriteImplementation("FB_Sample.ActFbd", edited);

        Assert.True(result.Applied, result.Error);
        Assert.True(result.Verified, result.Error);
        Assert.Contains("bD", result.DiffPreview);
        var after = Utf8(File.ReadAllBytes(path));
        Assert.Equal(before.Replace(stored, edited), after);
        // The comment value with a lone LF, a character reference and non-ASCII text keeps its bytes.
        Assert.Contains("\"Zeile 1\nZeile 2&#xD;\r\nGrüße °C µs\"", after);
        Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(Bom));
    }

    [Fact]
    public async Task A_minified_body_is_written_with_line_breaks_and_stays_the_same_model()
    {
        var path = PathOf("FB_Sample.TcPOU");
        var stored = StoredBody(path, "ActFbd");

        var result = await WriteImplementation("FB_Sample.ActFbd", GraphicalXml.Minify(stored));

        Assert.True(result.Verified, result.Error);
        Assert.Contains(result.Warnings, w => w.Contains("same model", StringComparison.Ordinal));
        var now = StoredBody(path, "ActFbd");
        Assert.True(GraphicalXml.SameModel(stored, now));
        Assert.Equal(GraphicalXml.Values(GraphicalXml.Parse(stored)), GraphicalXml.Values(GraphicalXml.Parse(now)));
        Assert.Contains("<XmlArchive>\r\n<Data>", now);
    }

    [Fact]
    public async Task A_graphical_body_that_lost_a_network_is_refused_until_allow_removal_matches()
    {
        var path = PathOf("FB_Sample.TcPOU");
        var before = File.ReadAllBytes(path);
        var stored = StoredBody(path, "ActFbd");
        var cut = NwlNetworks.Delete(stored, "#2");

        var refused = await WriteImplementation("FB_Sample.ActFbd", cut);
        Assert.False(refused.Applied);
        Assert.Contains("allowRemoval", refused.Error);
        Assert.NotNull(refused.RemovalCount);
        Assert.NotEmpty(refused.Removals!);
        Assert.Equal(before, File.ReadAllBytes(path));

        var written = await WriteImplementation("FB_Sample.ActFbd", cut, allowRemoval: refused.RemovalCount);
        Assert.True(written.Verified, written.Error);
        Assert.Equal(NwlNetworks.List(stored).Count - 1, NwlNetworks.List(StoredBody(path, "ActFbd")).Count);
        var text = Utf8(File.ReadAllBytes(path));
        Assert.Contains("<![CDATA[M_Calc := nIn * 2; // Faktor ä\r\n]]>", text);
    }

    [Fact]
    public async Task St_text_or_another_root_never_replaces_a_diagram()
    {
        var path = PathOf("FB_Sample.TcPOU");
        var before = File.ReadAllBytes(path);

        var st = await WriteImplementation("FB_Sample.ActFbd", "bOut1 := bA;");
        Assert.Contains("ST text never replaces a diagram", st.Error);
        var cfc = await WriteImplementation("FB_Sample.ActFbd", "<CFC><XmlArchive /></CFC>");
        Assert.Contains("wrong root element", cfc.Error);
        var broken = await WriteImplementation("FB_Sample.ActFbd", "<NWL><XmlArchive>");
        Assert.Contains("not well-formed", broken.Error);
        var graphicalIntoSt = await WriteImplementation("FB_Sample.M_Calc", StoredBody(path, "ActFbd"));
        Assert.Contains("implemented in ST", graphicalIntoSt.Error);

        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task An_sfc_body_may_change_attribute_values_but_not_its_structure()
    {
        var path = PathOf("PRG_Seq.TcPOU");
        var before = File.ReadAllText(path);
        var stored = StoredBody(path);
        Assert.Contains("\"Init\"", stored);

        var structural = await WriteImplementation("PRG_Seq", stored.Replace("<o t=\"SFCStep\">", "<o t=\"SFCStep\"><v n=\"Extra\">1</v>", StringComparison.Ordinal));
        Assert.False(structural.Applied);
        Assert.StartsWith("SFC:", structural.Error);
        Assert.Equal(before, File.ReadAllText(path));

        var renamed = stored.Replace("<v n=\"Value\">\"Init\"</v>", "<v n=\"Value\">\"Start\"</v>");
        var result = await WriteImplementation("PRG_Seq", renamed);
        Assert.True(result.Verified, result.Error);
        Assert.Contains(result.Warnings, w => w.StartsWith("SFC attribute changed", StringComparison.Ordinal));
        Assert.Equal(before.Replace(stored, renamed), File.ReadAllText(path));
    }

    [Fact]
    public async Task A_cfc_file_write_goes_through_the_cfc_validator()
    {
        var path = PathOf("PRG_Chart.TcPOU");
        var before = File.ReadAllText(path);
        var stored = StoredBody(path);

        // A box with one text too few: XAE leaves such a POU unbound, so the file write is refused like the IDE write.
        var box = CfcEditor.ListElements(stored).First(e => e.Kind == "box");
        var shortened = BodyEdit.Apply(stored, r =>
        {
            var item = r.Descendants("o").First(o => o.Elements("v").Any(v => (string?)v.Attribute("n") == "Id" && v.Value == box.Id + "L"));
            BodyEdit.List(BodyEdit.Field(item, "Texts"), "InnerList").Elements().First().Remove();
        });
        var refused = await WriteImplementation("PRG_Chart", shortened);
        Assert.False(refused.Applied);
        Assert.Contains("unbound", refused.Error);
        Assert.Equal(before, File.ReadAllText(path));

        // An edit made with the CFC operations passes.
        var added = CfcEditor.Apply(stored,
        [
            new CfcElementOperation("cfc_add_box") { BoxType = "OR" },
            new CfcElementOperation("cfc_add_input") { Text = "bA", DestElementId = "@1", DestPin = "1" },
            new CfcElementOperation("cfc_add_input") { Text = "bB", DestElementId = "@1", DestPin = "2" },
            new CfcElementOperation("cfc_add_output") { Text = "bOut", SourceElementId = "@1" },
        ]).Body;
        var result = await WriteImplementation("PRG_Chart", added);
        Assert.True(result.Verified, result.Error);
        Assert.Contains("CFCBoxElement", StoredBody(path));
    }

    [Fact]
    public async Task An_sfc_file_write_takes_proven_structure_and_refuses_a_second_initial_step()
    {
        var path = PathOf("PRG_Seq.TcPOU");
        var stored = StoredBody(path);
        var step = SfcEditor.ListElements(stored).First(e => e.Kind == "Step" && !e.Name.Contains("(initial)")).Name;

        var second = BodyEdit.Apply(stored, r => Sfc.SetAttribute(Sfc.Named(r, "SFCStep", step), SfcAttributeIds.InitStep, "TRUE"));
        var refused = await WriteImplementation("PRG_Seq", second);
        Assert.False(refused.Applied);
        Assert.StartsWith("SFC:", refused.Error);

        var added = SfcEditor.Apply(stored, [new SfcOperation("sfc_add_step_transition") { Step = step, NewName = "Step2", Condition = "bGo" }]).Body;
        var result = await WriteImplementation("PRG_Seq", added);
        Assert.True(result.Verified, result.Error);
        Assert.Contains(SfcEditor.ListElements(StoredBody(path)), e => e.Kind == "Step" && e.Name == "Step2");
    }

    [Fact]
    public void A_spliced_body_with_an_xml_declaration_loses_only_the_declaration()
    {
        var path = PathOf("FB_Sample.TcPOU");
        var doc = TcPlcObjectDocument.Load(path);
        var stored = doc.GetGraphicalImplementationXml(["ActFbd"])!;

        doc.SetGraphicalImplementationXml("﻿<?xml version=\"1.0\"?>\r\n" + stored, ["ActFbd"]);

        Assert.False(doc.IsModified);
        Assert.Throws<GraphicalBodyException>(() => doc.SetGraphicalImplementationXml("<SFC />", ["ActFbd"]));
        Assert.False(doc.IsModified);
    }
}
