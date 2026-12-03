using System.Text;
using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Source.Tests;

/// <summary>The import and export protocol of hardening plan section 3, without XAE: manifest, plan, post-checks.</summary>
public sealed class PlcImportProtocolTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "TwinCatMcpTests", Guid.NewGuid().ToString("N"));

    public PlcImportProtocolTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Write(string name, string text)
    {
        var path = Path.Combine(_directory, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(true));
        return path;
    }

    private const string Project = "TIPC^Plc^Plc Project";

    // A 4026-shaped export: an FBD function block with an ST action, a method and a property with Get and Set,
    // a GVL, a data type, an interface listed only in the project structure, and a library reference.
    private const string Export = """
        <?xml version="1.0" encoding="utf-8"?>
        <project xmlns="http://www.plcopen.org/xml/tc6_0200">
          <types>
            <dataTypes><dataType name="ST_Data"><baseType><struct/></baseType>
              <addData><data name="http://www.3s-software.com/plcopenxml/objectid" handleUnknown="discard"><ObjectId>d0000000-0000-0000-0000-000000000001</ObjectId></data></addData>
            </dataType></dataTypes>
            <pous>
              <pou name="FB_Motor" pouType="functionBlock">
                <interface/>
                <actions><action name="ActReset"><body><ST><xhtml xmlns="http://www.w3.org/1999/xhtml">bA := FALSE; // reset
        </xhtml></ST></body>
                  <addData><data name="http://www.3s-software.com/plcopenxml/objectid" handleUnknown="discard"><ObjectId>a0000000-0000-0000-0000-000000000001</ObjectId></data></addData>
                </action></actions>
                <body><FBD/></body>
                <addData>
                  <data name="http://www.3s-software.com/plcopenxml/method" handleUnknown="implementation"><Method name="Start" ObjectId="m0000000-0000-0000-0000-000000000001"><body><ST>
                    <xhtml xmlns="http://www.w3.org/1999/xhtml">Start := TRUE;</xhtml>
                  </ST></body><InterfaceAsPlainText><xhtml xmlns="http://www.w3.org/1999/xhtml">METHOD Start : BOOL</xhtml></InterfaceAsPlainText></Method></data>
                  <data name="http://www.3s-software.com/plcopenxml/property" handleUnknown="implementation"><Property name="Speed" ObjectId="p0000000-0000-0000-0000-000000000001">
                    <GetAccessor><body><ST><xhtml xmlns="http://www.w3.org/1999/xhtml">Speed := 7;</xhtml></ST></body></GetAccessor>
                    <SetAccessor><body><ST><xhtml xmlns="http://www.w3.org/1999/xhtml">bA := Speed &gt; 0;</xhtml></ST></body></SetAccessor>
                  </Property></data>
                  <data name="http://www.3s-software.com/plcopenxml/interfaceasplaintext" handleUnknown="implementation"><InterfaceAsPlainText><xhtml xmlns="http://www.w3.org/1999/xhtml">FUNCTION_BLOCK FB_Motor</xhtml></InterfaceAsPlainText></data>
                  <data name="http://www.3s-software.com/plcopenxml/objectid" handleUnknown="discard"><ObjectId>f0000000-0000-0000-0000-000000000001</ObjectId></data>
                </addData>
              </pou>
            </pous>
          </types>
          <instances><configurations/></instances>
          <addData>
            <data name="http://www.3s-software.com/plcopenxml/globalvars" handleUnknown="implementation">
              <globalVars name="GVL_Io"><addData><data name="http://www.3s-software.com/plcopenxml/objectid" handleUnknown="discard"><ObjectId>g0000000-0000-0000-0000-000000000001</ObjectId></data></addData></globalVars>
            </data>
            <data name="http://www.3s-software.com/plcopenxml/libraries" handleUnknown="implementation">
              <Libraries><Library Name="#Tc2_Standard" Namespace="Tc2_Standard"/></Libraries>
            </data>
            <data name="http://www.3s-software.com/plcopenxml/projectstructure" handleUnknown="discard">
              <ProjectStructure>
                <Folder Name="POUs">
                  <Object Name="FB_Motor" ObjectId="f0000000-0000-0000-0000-000000000001">
                    <Object Name="ActReset" ObjectId="a0000000-0000-0000-0000-000000000001"/>
                    <Object Name="Start" ObjectId="m0000000-0000-0000-0000-000000000001"/>
                    <Object Name="Speed" ObjectId="p0000000-0000-0000-0000-000000000001"/>
                  </Object>
                  <Object Name="I_Drive" ObjectId="i0000000-0000-0000-0000-000000000001"/>
                </Folder>
                <Folder Name="GVLs"><Object Name="GVL_Io" ObjectId="g0000000-0000-0000-0000-000000000001"/></Folder>
                <Folder Name="DUTs"><Object Name="ST_Data" ObjectId="d0000000-0000-0000-0000-000000000001"/></Folder>
              </ProjectStructure>
            </data>
          </addData>
        </project>
        """;

    private PlcOpenManifest Manifest(string text = Export) => PlcOpenManifest.Read(Write($"export-{Guid.NewGuid():N}.xml", text));

    // ---- manifest ----

    /// <summary>XAE's own CFC and SFC exports put an empty ST element before the addData that holds the chart.</summary>
    [Theory]
    [InlineData("cfc-elements.plcopen.xml", "CFC")]
    [InlineData("sfc-step-transition-jump.plcopen.xml", "SFC")]
    public void The_language_of_a_cfc_or_sfc_export_comes_from_its_chart_not_the_empty_st_element(string fixture, string language)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical", "3.1.4026.27", fixture));
        var pou = Manifest(text).Objects.Single(o => o.Kind is "POU" or "Pou" || o.Language is not null);
        Assert.Equal(language, pou.Language);
        Assert.True(pou.StBodies is null || !pou.StBodies.ContainsKey(""), "the empty ST element is not an ST body");
    }

    [Fact]
    public void The_manifest_lists_every_object_with_children_guids_st_bodies_folders_and_libraries()
    {
        var manifest = Manifest();
        var fb = manifest.Objects.Single(o => o.Name == "FB_Motor");
        Assert.Equal("POUs^FB_Motor", fb.LandingPath);
        Assert.Equal("FBD", fb.Language);
        Assert.Equal("f0000000-0000-0000-0000-000000000001", fb.ObjectId);
        Assert.Equal(new[] { "Action ActReset", "Method Start", "Property Speed" }, fb.Children);
        Assert.Equal(new[] { "Speed" }, fb.ChildrenWithoutPlainText);
        Assert.Equal(new[] { "FB_Motor.Speed" }, fb.WithoutPlainText());
        Assert.Contains("ActReset", fb.StBodies!.Keys);
        Assert.Equal("Speed := 7;", fb.StBodies["Speed^Get"]);
        // XAE indents the xhtml element; only its own text is the body.
        Assert.Equal("Start := TRUE;", fb.StBodies["Start"]);
        Assert.Equal("bA := Speed > 0;", fb.StBodies["Speed^Set"]);
        Assert.Matches("^[0-9a-f]{64}$", fb.Sha256);

        Assert.Equal("GVLs^GVL_Io", manifest.Objects.Single(o => o.Kind == "globalVars").LandingPath);
        Assert.Equal("DUTs^ST_Data", manifest.Objects.Single(o => o.Kind == "dataType").LandingPath);
        var other = manifest.Objects.Single(o => o.Kind == "other");
        Assert.Equal("POUs^I_Drive", other.LandingPath);
        Assert.Equal(new[] { "POUs", "GVLs", "DUTs" }, manifest.Folders);
        Assert.Equal(new[] { "#Tc2_Standard" }, manifest.Libraries);
        Assert.True(manifest.HasProjectStructure);
    }

    [Fact]
    public void A_target_folder_is_written_into_a_staged_copy_only()
    {
        var source = Write("source.xml", Export);
        var staged = PlcOpenManifest.StageWithTargetFolder(source, "Imported^Drives", Path.Combine(_directory, "stage"));
        Assert.Equal(Export, File.ReadAllText(source).TrimStart('﻿'));
        var manifest = PlcOpenManifest.Read(staged);
        Assert.Equal("Imported^Drives^POUs^FB_Motor", manifest.Objects.Single(o => o.Name == "FB_Motor").LandingPath);
        Assert.Equal("Imported^Drives^GVLs^GVL_Io", manifest.Objects.Single(o => o.Name == "GVL_Io").LandingPath);
        Assert.Contains("Imported^Drives", manifest.Folders!);

        Assert.Throws<ArgumentException>(() => PlcOpenManifest.StageWithTargetFolder(source, "POUs.Sub", Path.Combine(_directory, "stage2")));
        Assert.Throws<ArgumentException>(() => PlcOpenManifest.StageWithTargetFolder(source, "POUs^^Sub", Path.Combine(_directory, "stage2")));
        var flat = Write("flat.xml", Export[..Export.IndexOf("<data name=\"http://www.3s-software.com/plcopenxml/projectstructure\"", StringComparison.Ordinal)] + "</addData></project>");
        var error = Assert.Throws<ArgumentException>(() => PlcOpenManifest.StageWithTargetFolder(flat, "Imported", Path.Combine(_directory, "stage3")));
        Assert.Contains("no project structure", error.Message);
    }

    // ---- snapshots ----

    private static PlcTreeEntry E(string relative, string kind, string? guid = null, string? language = null, string? declaration = null, string? body = null)
        => new($"{Project}^{relative}", relative, relative.Split('^')[^1], kind, guid, language, declaration, body, body);

    private static PlcTreeSnapshot Tree(params PlcTreeEntry[] entries) => new(Project, [new PlcTreeEntry(Project, "", "Plc Project", "PlcProject"), .. entries]);

    private static PlcTreeEntry[] Motor(string guid = "{f0000000-0000-0000-0000-000000000001}", string fp = "fp1", bool withMethod = true, string? actionBody = null)
    {
        var list = new List<PlcTreeEntry>
        {
            E("POUs", "Folder"),
            E("POUs^FB_Motor", "FunctionBlock", guid, "FBD", "d1", fp),
            E("POUs^FB_Motor^ActReset", "Action", null, "ST", null, actionBody ?? PlcCodeComparison.Fingerprint("bA := FALSE; // reset\n")),
            E("POUs^FB_Motor^Speed", "Property", null, null, "dp", null),
            E("POUs^FB_Motor^Speed^Get", "PropertyGet", null, "ST", "dg", PlcCodeComparison.Fingerprint("Speed := 7;")),
            E("POUs^FB_Motor^Speed^Set", "PropertySet", null, "ST", "ds", PlcCodeComparison.Fingerprint("bA := Speed > 0;")),
        };
        if (withMethod)
            list.Add(E("POUs^FB_Motor^Start", "Method", null, "ST", "dm", PlcCodeComparison.Fingerprint("Start := TRUE;")));
        return [.. list];
    }

    private static readonly PlcTreeEntry[] OtherFolders = [E("GVLs", "Folder"), E("DUTs", "Folder"), E("References", "LibraryManager")];

    private static readonly PlcTreeEntry[] RestOfExport =
        [E("GVLs^GVL_Io", "Gvl"), E("DUTs^ST_Data", "Struct"), E("POUs^I_Drive", "Interface")];

    [Fact]
    public void Snapshot_changes_list_created_removed_guid_and_body_changes()
    {
        var before = Tree(Motor());
        var after = Tree([.. Motor(guid: "{99999999-0000-0000-0000-000000000001}", fp: "fp2", withMethod: false), E("POUs^FB_New", "FunctionBlock")]);
        var changes = PlcTreeChanges.Compare(before, after);
        Assert.Equal(new[] { "POUs^FB_New" }, changes.Created);
        Assert.Equal(new[] { "POUs^FB_Motor^Start" }, changes.Removed);
        Assert.Single(changes.GuidChanged);
        Assert.Equal(new[] { "POUs^FB_Motor" }, changes.BodyChanged);
        Assert.True(PlcTreeChanges.SameGuid("{ABC}", "abc"));
        Assert.Equal(new[] { "Action ActReset", "Property Speed", "PropertyGet Speed^Get", "PropertySet Speed^Set", "Method Start" }, before.MembersOf("POUs^FB_Motor"));
    }

    // ---- export check ----

    [Fact]
    public void An_export_that_misses_a_child_or_an_object_is_incomplete()
    {
        var tree = Tree([.. Motor(), E("POUs^FB_Motor^Stop", "Method"), E("POUs^FB_Pump", "FunctionBlock")]);
        var expected = PlcExportCheck.Expect(tree, "POUs");
        Assert.Contains(expected, e => e.Name == "FB_Motor" && e.Members.Contains("Method Stop"));
        var check = PlcExportCheck.Compare(Manifest(), expected);
        Assert.False(check.Complete);
        Assert.Equal(new[] { "FB_Motor.Stop (Method)" }, check.MissingChildren);
        Assert.Equal(new[] { "POUs^FB_Pump (FunctionBlock)" }, check.MissingObjects);
        Assert.Equal(new[] { "FB_Motor.Speed", "ST_Data" }, check.WithoutPlainText);

        var complete = PlcExportCheck.Compare(Manifest(), PlcExportCheck.Expect(Tree(Motor()), "POUs^FB_Motor"));
        Assert.True(complete.Complete);
    }

    // ---- plan ----

    [Fact]
    public void Without_conflicts_every_object_is_created_and_missing_folders_are_listed()
    {
        var plan = PlcOpenImportPlanner.Plan(Manifest(), Tree(), "fail", "3.1.4026.27");
        Assert.False(plan.Refused, string.Join(" | ", plan.Refusals));
        Assert.All(plan.Objects, o => Assert.Equal("create", o.Action));
        Assert.Equal(new[] { "DUTs", "GVLs", "POUs" }, plan.FoldersToCreate.Order());
        Assert.Equal(PlcOpenConflictModes.OptionNone, plan.Option);
        Assert.Contains(plan.Warnings, w => w.Contains("Tc2_Standard"));
    }

    [Fact]
    public void Fail_refuses_every_conflict_including_gvls_data_types_and_listed_objects()
    {
        var plan = PlcOpenImportPlanner.Plan(Manifest(), Tree([.. Motor(), .. OtherFolders, .. RestOfExport]), "fail", "3.1.4026.27");
        Assert.True(plan.Refused);
        Assert.Null(plan.Option);
        foreach (var name in new[] { "FB_Motor", "GVL_Io", "ST_Data", "I_Drive" })
            Assert.Contains(plan.Refusals, r => r.Contains($"'{name}'") && r.Contains("onConflict=fail"));
    }

    [Fact]
    public void A_name_in_another_folder_and_an_existing_library_are_refused_in_every_mode()
    {
        foreach (var mode in PlcOpenConflictModes.All)
        {
            var tree = Tree(E("Other", "Folder"), E("Other^GVL_Io", "Gvl"), E("References", "LibraryManager"), E("References^Tc2_Standard", "LibraryReference"));
            var plan = PlcOpenImportPlanner.Plan(Manifest(), tree, mode, "3.1.4026.27");
            Assert.Contains(plan.Refusals, r => r.Contains("exists at 'Other^GVL_Io'"));
            Assert.Contains(plan.Refusals, r => r.Contains("library reference '#Tc2_Standard'"));
        }
    }

    [Theory]
    [InlineData("3.1.4026.27", null)]
    [InlineData("3.1.4024.78", "3.1.4024")]
    [InlineData(null, "could not be read")]
    public void Replace_is_offered_on_4026_only(string? build, string? refusal)
    {
        var plan = PlcOpenImportPlanner.Plan(Manifest(), Tree([.. Motor(), .. OtherFolders]), "replace", build);
        if (refusal is null)
        {
            Assert.False(plan.Refused, string.Join(" | ", plan.Refusals));
            Assert.Equal(PlcOpenConflictModes.OptionReplace, plan.Option);
            Assert.Equal("replace", plan.Objects.Single(o => o.Name == "FB_Motor").Action);
        }
        else
            Assert.Contains(plan.Refusals, r => r.Contains(refusal));
    }

    [Fact]
    public void Replace_names_the_children_it_would_delete_and_needs_consent()
    {
        var tree = Tree([.. Motor(), E("POUs^FB_Motor^Stop", "Method"), .. OtherFolders]);
        var refused = PlcOpenImportPlanner.Plan(Manifest(), tree, "replace", "3.1.4026.27");
        Assert.Contains(refused.Refusals, r => r.Contains("Method Stop") && r.Contains("allowChildRemoval"));
        var allowed = PlcOpenImportPlanner.Plan(Manifest(), tree, "replace", "3.1.4026.27", allowChildRemoval: true);
        Assert.False(allowed.Refused, string.Join(" | ", allowed.Refusals));
        Assert.Equal(new[] { "Method Stop" }, allowed.Objects.Single(o => o.Name == "FB_Motor").ChildrenRemoved);
    }

    [Fact]
    public void Replace_skip_and_rename_are_refused_for_kinds_the_probe_did_not_cover_and_for_a_language_change()
    {
        var gvl = PlcOpenImportPlanner.Plan(Manifest(), Tree([.. OtherFolders, E("GVLs^GVL_Io", "Gvl")]), "skip", "3.1.4026.27");
        Assert.Contains(gvl.Refusals, r => r.Contains("GVL_Io") && r.Contains("function block"));
        var stMotor = Motor().Select(e => e.Name == "FB_Motor" ? e with { Language = "ST" } : e).ToArray();
        var language = PlcOpenImportPlanner.Plan(Manifest(), Tree([.. stMotor, .. OtherFolders]), "replace", "3.1.4026.27");
        Assert.Contains(language.Refusals, r => r.Contains("never changes the body language"));
        var notFolder = PlcOpenImportPlanner.Plan(Manifest(), Tree(E("POUs", "FunctionBlock")), "fail", "3.1.4026.27");
        Assert.Contains(notFolder.Refusals, r => r.Contains("not a folder"));
    }

    [Theory]
    [InlineData("skip", PlcOpenConflictModes.OptionSkip)]
    [InlineData("rename", PlcOpenConflictModes.OptionRename)]
    [InlineData("REPLACE", PlcOpenConflictModes.OptionReplace)]
    public void Modes_map_to_the_measured_import_options(string mode, int option)
    {
        Assert.Equal(option, PlcOpenConflictModes.Option(mode, "3.1.4026.27").Option);
        var plan = PlcOpenImportPlanner.Plan(Manifest(), Tree([.. Motor(), .. OtherFolders]), mode, "3.1.4026.27");
        Assert.Equal(option, plan.Option);
        Assert.Throws<ArgumentException>(() => PlcOpenConflictModes.Normalize("overwrite"));
        Assert.Equal(4024, PlcOpenConflictModes.ParseBuild("3.1.4024.78"));
    }

    [Fact]
    public void A_CFC_body_that_only_moved_counts_as_changed()
    {
        // The semantic fingerprint leaves out the layout, which is user data in CFC; the exact hash does not.
        var body = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical", "3.1.4026.27", "cfc-elements.xml"));
        var moved = body.Replace("\"0, 440, 200, 40\"", "\"300, 900, 200, 40\"");
        Assert.NotEqual(body, moved);
        Assert.Equal(PlcBodyFingerprint.Of(body), PlcBodyFingerprint.Of(moved));

        PlcTreeEntry Entry(string text) => new($"{Project}^POUs^P", "POUs^P", "P", "Program", null, "CFC", "d", PlcCodeComparison.Fingerprint(text), PlcBodyFingerprint.Of(text));
        Assert.False(PlcImportCheck.TextChanged(Entry(body), Entry(body)));
        Assert.True(PlcImportCheck.TextChanged(Entry(body), Entry(moved)));
    }

    // ---- post-check ----

    private PlcImportPlan PlanFor(string mode, PlcTreeSnapshot before, bool allowChildRemoval = false)
    {
        var manifest = PlcOpenManifest.Read(Write($"fb-{Guid.NewGuid():N}.xml", FbOnly));
        var plan = PlcOpenImportPlanner.Plan(manifest, before, mode, "3.1.4026.27", allowChildRemoval);
        Assert.False(plan.Refused, string.Join(" | ", plan.Refusals));
        return plan;
    }

    // The export above with the function block only.
    private static string FbOnly => Export
        .Replace(Export[Export.IndexOf("<dataTypes>", StringComparison.Ordinal)..(Export.IndexOf("</dataTypes>", StringComparison.Ordinal) + 12)], "<dataTypes/>")
        .Replace(Export[Export.IndexOf("<data name=\"http://www.3s-software.com/plcopenxml/globalvars\"", StringComparison.Ordinal)..Export.IndexOf("<data name=\"http://www.3s-software.com/plcopenxml/projectstructure\"", StringComparison.Ordinal)], "")
        .Replace("<Object Name=\"I_Drive\" ObjectId=\"i0000000-0000-0000-0000-000000000001\"/>", "")
        .Replace("<Folder Name=\"GVLs\"><Object Name=\"GVL_Io\" ObjectId=\"g0000000-0000-0000-0000-000000000001\"/></Folder>", "")
        .Replace("<Folder Name=\"DUTs\"><Object Name=\"ST_Data\" ObjectId=\"d0000000-0000-0000-0000-000000000001\"/></Folder>", "");

    [Fact]
    public void A_created_object_with_every_child_and_the_file_s_st_bodies_passes()
    {
        var before = Tree(E("POUs", "Folder"));
        var check = PlcImportCheck.Evaluate(PlanFor("fail", before), before, Tree(Motor()));
        Assert.True(check.Succeeded, string.Join(" | ", check.Problems));
        Assert.Equal("Created", check.Objects.Single().State);
    }

    [Fact]
    public void A_missing_child_a_wrong_st_body_and_an_unexpected_copy_fail_the_check()
    {
        var before = Tree(E("POUs", "Folder"));
        var plan = PlanFor("fail", before);
        var noMethod = PlcImportCheck.Evaluate(plan, before, Tree(Motor(withMethod: false)));
        Assert.False(noMethod.Succeeded);
        Assert.Contains(noMethod.Problems, p => p.Contains("Method Start"));

        var wrongBody = PlcImportCheck.Evaluate(plan, before, Tree(Motor(actionBody: PlcCodeComparison.Fingerprint("bA := TRUE;"))));
        Assert.Contains(wrongBody.Problems, p => p.Contains("ST body of ActReset"));

        var copy = PlcImportCheck.Evaluate(plan, before, Tree([.. Motor(), E("POUs^FB_Motor_1", "FunctionBlock")]));
        Assert.False(copy.Succeeded);
        Assert.Equal(new[] { "POUs^FB_Motor_1 (FunctionBlock)" }, copy.UnexpectedObjects);
        Assert.Contains(copy.Problems, p => p.Contains("renamed copy"));
    }

    [Fact]
    public void A_replace_lists_fingerprints_and_fails_on_an_unannounced_removal_or_a_new_guid()
    {
        var before = Tree([.. Motor(fp: "old"), E("POUs^FB_Motor^Stop", "Method", null, "ST", "dx", "fx")]);
        var plan = PlanFor("replace", before, allowChildRemoval: true);
        var after = Tree(Motor(fp: "new"));
        var check = PlcImportCheck.Evaluate(plan, before, after);
        Assert.True(check.Succeeded, string.Join(" | ", check.Problems));
        var state = check.Objects.Single();
        Assert.Equal("Replaced", state.State);
        Assert.Equal(new[] { "Method Stop" }, state.RemovedChildren);
        Assert.Contains(state.FingerprintChanges!, f => f.StartsWith("FB_Motor: body changed", StringComparison.Ordinal));
        Assert.Contains("POUs^FB_Motor^Stop (Method)", check.RemovedChildren);

        // A removal the plan did not name: the child is in the file, the replace dropped it anyway.
        var dropped = PlcImportCheck.Evaluate(plan, before, Tree(Motor(fp: "new", withMethod: false)));
        Assert.False(dropped.Succeeded);
        Assert.Contains(dropped.Problems, p => p.Contains("Method Start") && p.Contains("did not name"));

        var newGuid = PlcImportCheck.Evaluate(plan, before, Tree(Motor(guid: "{12345678-0000-0000-0000-000000000000}", fp: "new")));
        Assert.Contains(newGuid.Problems, p => p.Contains("GUID changed"));
    }

    [Fact]
    public void Skip_must_leave_the_object_alone_and_rename_must_add_a_copy()
    {
        var before = Tree(Motor());
        var skip = PlanFor("skip", before);
        Assert.True(PlcImportCheck.Evaluate(skip, before, Tree(Motor())).Succeeded);
        var touched = PlcImportCheck.Evaluate(skip, before, Tree(Motor(fp: "changed")));
        Assert.Contains(touched.Problems, p => p.Contains("although the import skips it"));

        var rename = PlanFor("rename", before);
        var copy = Motor().Select(e => e with { RelativePath = e.RelativePath.Replace("FB_Motor", "FB_Motor_1"), Name = e.Name == "FB_Motor" ? "FB_Motor_1" : e.Name,
            Guid = e.Guid is null ? null : "{77777777-0000-0000-0000-000000000000}" }).Where(e => e.RelativePath != "POUs").ToArray();
        var renamed = PlcImportCheck.Evaluate(rename, before, Tree([.. Motor(), .. copy]));
        Assert.True(renamed.Succeeded, string.Join(" | ", renamed.Problems));
        Assert.Equal("POUs^FB_Motor_1", renamed.Objects.Single().TreePath);
        Assert.Empty(renamed.UnexpectedObjects);
        var none = PlcImportCheck.Evaluate(rename, before, Tree(Motor()));
        Assert.False(none.Succeeded);
    }

    [Fact]
    public void Objects_removed_outside_the_plan_fail_the_check()
    {
        var before = Tree([E("POUs", "Folder"), E("POUs^FB_Other", "FunctionBlock")]);
        var check = PlcImportCheck.Evaluate(PlanFor("fail", before), before, Tree(Motor()));
        Assert.Contains(check.Problems, p => p.Contains("removed POUs^FB_Other"));
    }

    // ---- native import post-check ----

    private static string Pou(string name, string id, string body = "bOut := bIn;") =>
        $$"""<?xml version="1.0" encoding="utf-8"?><TcPlcObject Version="1.1.0.1"><POU Name="{{name}}" Id="{{{id}}}"><Declaration><![CDATA[FUNCTION_BLOCK {{name}}]]></Declaration><Implementation><ST><![CDATA[{{body}}]]></ST></Implementation><Action Name="Act" Id="{{{id[..^1]}}9}"><Implementation><ST><![CDATA[x := 1;]]></ST></Implementation></Action></POU></TcPlcObject>""";

    private static PlcTreeEntry[] Imported(string name, string id, string body = "bOut := bIn;", bool withAction = true)
    {
        var list = new List<PlcTreeEntry> { E($"POUs^{name}", "FunctionBlock", "{" + id + "}", "ST", PlcCodeComparison.Fingerprint($"FUNCTION_BLOCK {name}"), PlcCodeComparison.Fingerprint(body)) };
        if (withAction)
            list.Add(E($"POUs^{name}^Act", "Action", null, "ST", null, PlcCodeComparison.Fingerprint("x := 1;")));
        return [.. list];
    }

    private const string IdA = "11111111-2222-3333-4444-555555555555";
    private const string IdB = "66666666-7777-8888-9999-000000000000";
    private const string IdC = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    [Fact]
    public void A_native_batch_is_itemised_per_file()
    {
        var a = Write("FB_A.TcPOU", Pou("FB_A", IdA));
        var b = Write("FB_B.TcPOU", Pou("FB_B", IdB));
        var c = Write("FB_C.TcPOU", Pou("FB_C", IdC));
        var before = Tree(E("POUs", "Folder"));

        var all = NativeImportCheckResult.Evaluate([a, b, c], before, Tree([E("POUs", "Folder"), .. Imported("FB_A", IdA), .. Imported("FB_B", IdB), .. Imported("FB_C", IdC)]), "POUs");
        Assert.True(all.Succeeded, string.Join(" | ", all.Files.SelectMany(f => f.Problems)));
        Assert.Equal(new[] { "Action Act" }, all.Files[0].Children);
        Assert.Equal("{" + IdA + "}", all.Files[0].Guid);

        // XAE threw after files 1 and 3 (measured for a batch with an unknown object element).
        var partial = NativeImportCheckResult.Evaluate([a, b, c], before, Tree([E("POUs", "Folder"), .. Imported("FB_A", IdA), .. Imported("FB_C", IdC)]), "POUs");
        Assert.False(partial.Succeeded);
        Assert.Equal(new[] { "Created", "NotCreated", "Created" }, partial.Files.Select(f => f.State));
        Assert.Equal(new[] { "POUs^FB_A", "POUs^FB_C" }, partial.CreatedPaths);
    }

    [Fact]
    public void A_native_object_that_differs_from_its_file_or_got_a_new_guid_fails()
    {
        var a = Write("FB_A.TcPOU", Pou("FB_A", IdA));
        var before = Tree(E("POUs", "Folder"));
        var newGuid = NativeImportCheckResult.Evaluate([a], before, Tree([E("POUs", "Folder"), .. Imported("FB_A", IdB)]), "POUs");
        Assert.Contains(newGuid.Files[0].Problems, p => p.Contains("GUID"));
        var body = NativeImportCheckResult.Evaluate([a], before, Tree([E("POUs", "Folder"), .. Imported("FB_A", IdA, body: "bOut := FALSE;")]), "POUs");
        Assert.Equal(new[] { "FB_A implementation" }, body.Files[0].DifferentParts);
        var noAction = NativeImportCheckResult.Evaluate([a], before, Tree([E("POUs", "Folder"), .. Imported("FB_A", IdA, withAction: false)]), "POUs");
        Assert.Equal(new[] { "FB_A^Act (Action)" }, noAction.Files[0].MissingParts);
        var extra = NativeImportCheckResult.Evaluate([a], before, Tree([E("POUs", "Folder"), .. Imported("FB_A", IdA), E("POUs^FB_A_1", "FunctionBlock")]), "POUs");
        Assert.Equal(new[] { "POUs^FB_A_1 (FunctionBlock)" }, extra.UnexpectedObjects);
        Assert.Contains("POUs^FB_A_1", extra.CreatedPaths);
    }

    [Fact]
    public void Native_file_parts_join_every_text_node()
    {
        var path = Write("FB_Split.TcPOU", """<?xml version="1.0" encoding="utf-8"?><TcPlcObject><POU Name="FB_Split" Id="{11111111-2222-3333-4444-555555555555}"><Declaration><![CDATA[FUNCTION_BLOCK FB_Split]]></Declaration><Implementation><ST><![CDATA[a := arr[idx[1]]]]><![CDATA[> 0;]]></ST></Implementation><Property Name="P" Id="{11111111-2222-3333-4444-555555555556}"><Get Name="Get" Id="{11111111-2222-3333-4444-555555555557}"><Implementation><ST><![CDATA[P := 1;]]></ST></Implementation></Get></Property></POU></TcPlcObject>""");
        var parts = NativeFileParts.Read(path);
        Assert.Equal("a := arr[idx[1]]> 0;", parts[0].Implementation);
        Assert.Equal(new[] { "FB_Split", "FB_Split^P", "FB_Split^P^Get" }, parts.Select(p => p.Path));
        Assert.Equal("PropertyGet", parts[2].Kind);
    }
}
