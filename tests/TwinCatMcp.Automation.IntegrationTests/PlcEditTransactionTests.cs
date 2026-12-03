using TwinCatMcp.Automation.Models;
using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>Unit tests of the pure parts of edit_plc_object: verify mode, network operations, new errors and their owner. No IDE is needed.</summary>
public sealed class PlcEditTransactionTests
{
    private static string AndNetwork(NwlBuilder b, string target, string id, string title)
        => b.Network(b.Assign([(target, 0)], b.Operator("AND", "And", [b.Operand("bA"), b.Operand("bB")], [0, 0])), title: title, id: id);

    private static string ThreeNetworks()
    {
        var b = new NwlBuilder();
        return NwlBuilder.Body("Fbd", [AndNetwork(b, "bOut1", "4L", "first"), AndNetwork(b, "bOut2", "5L", "second"), AndNetwork(b, "bOut3", "6L", "third")]);
    }

    // ---- verify mode ----

    [Theory]
    [InlineData(null, PlcVerifyMode.None)]
    [InlineData("", PlcVerifyMode.None)]
    [InlineData("none", PlcVerifyMode.None)]
    [InlineData(" Check ", PlcVerifyMode.Check)]
    [InlineData("BUILD", PlcVerifyMode.Build)]
    public void Verify_modes_parse(string? text, PlcVerifyMode expected) => Assert.Equal(expected, PlcEditTransaction.ParseVerify(text));

    [Fact]
    public void An_unknown_verify_mode_is_refused() => Assert.Throws<ArgumentException>(() => PlcEditTransaction.ParseVerify("compile"));

    // ---- network operations ----

    [Fact]
    public void Operations_with_wrong_arguments_are_refused()
    {
        Assert.Throws<ArgumentException>(() => PlcEditTransaction.Normalize([]));
        Assert.Throws<ArgumentException>(() => PlcEditTransaction.Normalize([new PlcNetworkOperation("move", "1")]));
        Assert.Throws<ArgumentException>(() => PlcEditTransaction.Normalize([new PlcNetworkOperation("delete", "1", NetworkXml: "<o/>")]));
        Assert.Throws<ArgumentException>(() => PlcEditTransaction.Normalize([new PlcNetworkOperation("replace", "1")]));
        Assert.Throws<ArgumentException>(() => PlcEditTransaction.Normalize([new PlcNetworkOperation("insert", NetworkId: "4", NetworkXml: "<o/>")]));
        Assert.Throws<ArgumentException>(() => PlcEditTransaction.Normalize([new PlcNetworkOperation("delete", ExpectedNetworkHash: "abc")]));
        Assert.Throws<ArgumentException>(() => PlcEditTransaction.Normalize([new PlcNetworkOperation("delete")]));
        Assert.Throws<ArgumentException>(() => PlcEditTransaction.Normalize([new PlcNetworkOperation("insert", "two", NetworkXml: "<o/>")]));
        Assert.Equal("delete", PlcEditTransaction.Normalize([new PlcNetworkOperation(" Delete ", "1")])[0].Operation);
    }

    [Fact]
    public void Several_operations_run_in_order_and_find_networks_by_id_after_earlier_ones()
    {
        var body = ThreeNetworks();
        var info = GraphicalBodyInfo.Of(body)!;
        var b = new NwlBuilder();
        var inserted = AndNetwork(b, "bOut9", "90L", "inserted");
        var operations = PlcEditTransaction.Normalize([
            new PlcNetworkOperation("delete", NetworkId: info.Networks![0].Id, ExpectedNetworkHash: info.Networks[0].Hash),
            new PlcNetworkOperation("insert", "1", NetworkXml: inserted),
            // Still network 3 by its Id although the delete and the insert moved positions around it.
            new PlcNetworkOperation("delete", "1", NetworkId: info.Networks[2].Id),
        ]);
        Assert.Null(PlcEditTransaction.CheckNetworks(body, operations));

        var hints = new List<string>();
        var result = PlcEditTransaction.ApplyNetworkOperations(body, operations, "TIPC^P^P Project^PRG", hints, out var scope);
        var titles = NwlNetworks.List(result).Select(n => n.Title).ToList();
        Assert.Equal(["inserted", "second"], titles);
        Assert.Null(scope); // several operations: matched by content
        Assert.Single(hints); // "1" was only a hint for the third operation
    }

    [Fact]
    public void One_operation_names_its_scope()
    {
        var body = ThreeNetworks();
        var info = GraphicalBodyInfo.Of(body)!;
        var operations = PlcEditTransaction.Normalize([new PlcNetworkOperation("delete", NetworkId: info.Networks![1].Id)]);
        PlcEditTransaction.ApplyNetworkOperations(body, operations, "x", [], out var scope);
        Assert.Equal(new GraphicalEditScope("delete", 2), scope);
    }

    [Fact]
    public void A_stale_network_hash_is_a_conflict_before_anything_runs()
    {
        var body = ThreeNetworks();
        var info = GraphicalBodyInfo.Of(body)!;
        var operations = PlcEditTransaction.Normalize([
            new PlcNetworkOperation("delete", NetworkId: info.Networks![0].Id),
            new PlcNetworkOperation("delete", NetworkId: info.Networks[1].Id, ExpectedNetworkHash: new string('0', 16)),
        ]);
        var conflict = PlcEditTransaction.CheckNetworks(body, operations);
        Assert.NotNull(conflict);
        Assert.Equal(info.Networks[1].Hash, conflict.CurrentHash);
    }

    [Fact]
    public void Network_operations_on_an_st_body_are_refused()
        => Assert.Throws<ArgumentException>(() => PlcEditTransaction.ApplyNetworkOperations("x := 1;", PlcEditTransaction.Normalize([new PlcNetworkOperation("delete", "1")]), "x", [], out _));

    // ---- compiler messages ----

    [Fact]
    public void Error_lines_skip_summaries()
    {
        const string pane = "------ Build started: Project: Plc1 ------\r\n" +
                            "C:\\s\\Plc1\\POUs\\PRG_Edit.TcPOU(PRG_Edit)(3,5): error : Identifier 'bNope' not defined\r\n" +
                            "Compile complete -- 1 errors, 0 warnings\r\n" +
                            "========== Build: 0 succeeded, 1 failed, 0 up-to-date, 0 skipped ==========\r\n" +
                            "a warning about errorHandling\r\n";
        var lines = PlcEditTransaction.ErrorLines(pane);
        Assert.Single(lines);
        Assert.Contains("bNope", lines[0]);
    }

    [Fact]
    public void A_pane_delta_is_the_appended_text_or_all_of_a_cleared_pane()
    {
        Assert.Equal("new\n", PlcEditTransaction.PaneDelta("old\n", "old\nnew\n"));
        Assert.Equal("fresh\n", PlcEditTransaction.PaneDelta("old\n", "fresh\n"));
        Assert.Equal("", PlcEditTransaction.PaneDelta("old\n", null));
    }

    private static PlcIdeMessage Pane(string text) => new("Build", "Error", text);

    [Fact]
    public void New_errors_are_a_multiset_difference_without_line_numbers_split_by_owner()
    {
        var baseline = new[]
        {
            Pane(@"C:\s\POUs\PRG_Edit.TcPOU(PRG_Edit)(3,5): error : Identifier 'bOld' not defined"),
            Pane(@"C:\s\POUs\PRG_Other.TcPOU(PRG_Other)(1,1): error : Identifier 'bElse' not defined"),
        };
        var after = new[]
        {
            // The same error, moved by the edit: not new.
            Pane(@"C:\s\POUs\PRG_Edit.TcPOU(PRG_Edit)(9,5): error : Identifier 'bOld' not defined"),
            // Twice now, once before: new once.
            Pane(@"C:\s\POUs\PRG_Other.TcPOU(PRG_Other)(1,1): error : Identifier 'bElse' not defined"),
            Pane(@"C:\s\POUs\PRG_Other.TcPOU(PRG_Other)(4,1): error : Identifier 'bElse' not defined"),
            Pane(@"C:\s\POUs\PRG_Edit.TcPOU(PRG_Edit)(4,5): error : Identifier 'bNew' not defined"),
            // In a caller, naming the object.
            Pane(@"C:\s\POUs\MAIN.TcPOU(MAIN)(2,1): error : Identifier 'PRG_Edit' not defined"),
            // A warning is never an error.
            new PlcIdeMessage("Build", "Warning", "PRG_Edit: unused variable"),
        };
        var (mine, other) = PlcEditTransaction.NewErrors(baseline, after, ["PRG_Edit"], @"C:\s\POUs\PRG_Edit.TcPOU");
        Assert.Equal(2, mine.Count);
        Assert.Contains(mine, m => m.Description.Contains("bNew"));
        Assert.Contains(mine, m => m.Description.Contains("MAIN"));
        Assert.Single(other);
        Assert.Contains("bElse", other[0].Description);
    }

    [Fact]
    public void An_error_in_the_error_list_and_in_a_pane_is_one_error()
    {
        var after = new[]
        {
            new PlcIdeMessage("Error List", "Error", "Identifier 'bNew' not defined", @"C:\s\POUs\PRG_Edit.TcPOU", 4),
            Pane(@"C:\s\POUs\PRG_Edit.TcPOU(PRG_Edit)(4,5): error : Identifier 'bNew' not defined"),
        };
        var (mine, _) = PlcEditTransaction.NewErrors([], after, ["PRG_Edit"], @"C:\s\POUs\PRG_Edit.TcPOU");
        Assert.Single(mine);
        Assert.Equal("Error List", mine[0].Source);
    }

    [Fact]
    public void An_object_name_matches_as_a_whole_word_only()
    {
        Assert.True(PlcEditTransaction.BelongsTo(Pane("Identifier 'PRG_Edit' not defined"), ["PRG_Edit"], null));
        Assert.False(PlcEditTransaction.BelongsTo(Pane("Identifier 'PRG_Edit2' not defined"), ["PRG_Edit"], null));
        Assert.False(PlcEditTransaction.BelongsTo(Pane("Identifier 'xPRG_Edit' not defined"), ["PRG_Edit"], null));
        Assert.True(PlcEditTransaction.BelongsTo(new PlcIdeMessage("Error List", "Error", "Identifier 'x' not defined", @"D:\p\PRG_Edit.TcPOU"), ["Other"], @"C:\s\PRG_Edit.TcPOU"));
    }

    [Fact]
    public void A_file_whose_name_ends_with_the_object_file_name_is_another_object()
    {
        var caller = Pane(@"C:\s\Sol\Plc1\POUs\FB_PRG_Edit.TcPOU(6) : error: 'xIn' is no input of 'fbX'");
        Assert.False(PlcEditTransaction.BelongsTo(caller, ["PRG_Edit"], @"C:\s\Sol\Plc1\POUs\PRG_Edit.TcPOU"));
        Assert.False(PlcEditTransaction.BelongsTo(caller, ["PRG_Edit"], @"C:\s\Sol\Plc1\POUs\PRG_Edit.TcPOU", @"C:\s\Sol\Plc1"));
        // The object's own file still counts, and so does a caller's line that names the object.
        Assert.True(PlcEditTransaction.BelongsTo(Pane(@"C:\s\Sol\Plc1\POUs\PRG_Edit.TcPOU(6) : error: Identifier 'b' not defined"), ["PRG_Edit"],
            @"C:\s\Sol\Plc1\POUs\PRG_Edit.TcPOU", @"C:\s\Sol\Plc1"));
        Assert.True(PlcEditTransaction.BelongsTo(Pane(@"C:\s\Sol\Plc1\POUs\MAIN.TcPOU(3) : error: Identifier 'PRG_Edit' not defined"), ["PRG_Edit"],
            @"C:\s\Sol\Plc1\POUs\PRG_Edit.TcPOU", @"C:\s\Sol\Plc1"));
    }

    [Fact]
    public void A_folder_named_like_the_object_does_not_make_other_errors_belong_to_it()
    {
        var line = Pane(@"C:\s\Sol\Sorter\POUs\PRG_Caller.TcPOU(6) : error: Identifier 'bX' not defined");
        Assert.False(PlcEditTransaction.BelongsTo(line, ["Sorter"], @"C:\s\Sol\Sorter\POUs\Sorter.TcPOU"));
        Assert.False(PlcEditTransaction.BelongsTo(Pane(@"C:\s\Sol\Plc1\POUs\PRG_Edit.TcPOU(PRG_Edit)(4,5): error : Identifier 'bX' not defined"), ["Other"], null));
    }

    [Fact]
    public void A_line_without_a_path_needs_the_whole_file_name()
    {
        Assert.True(PlcEditTransaction.BelongsTo(Pane("error: in PRG_Edit.TcPOU: something"), ["Other"], @"C:\s\PRG_Edit.TcPOU"));
        Assert.False(PlcEditTransaction.BelongsTo(Pane("error: in FB_PRG_Edit.TcPOU: something"), ["Other"], @"C:\s\PRG_Edit.TcPOU"));
    }

    [Fact]
    public void An_error_of_a_same_named_object_in_another_plc_project_is_never_the_objects()
    {
        var other = Pane(@"C:\s\Sol\Plc2\POUs\MAIN.TcPOU(6) : error: Identifier 'MAIN' not defined");
        Assert.False(PlcEditTransaction.BelongsTo(other, ["MAIN"], @"C:\s\Sol\Plc1\POUs\MAIN.TcPOU", @"C:\s\Sol\Plc1"));
        Assert.False(PlcEditTransaction.BelongsTo(new PlcIdeMessage("Error List", "Error", "Identifier 'MAIN' not defined", @"C:\s\Sol\Plc2\POUs\MAIN.TcPOU"),
            ["MAIN"], @"C:\s\Sol\Plc1\POUs\MAIN.TcPOU", @"C:\s\Sol\Plc1"));
        Assert.True(PlcEditTransaction.InOtherPlcProject(other, @"C:\s\Sol\Plc1"));
        Assert.False(PlcEditTransaction.InOtherPlcProject(other, null));
    }

    [Fact]
    public void A_build_does_not_roll_back_for_an_old_error_in_another_plc_project()
    {
        // The check before the write covered Plc1 only; the build compiled Plc1 and Plc2.
        var baseline = PlcEditTransaction.RunMessages(Panes(null), Panes("Compile complete -- 0 errors, 0 warnings\r\n"));
        var built = "------ Build started: Project: Plc1 ------\r\nCompile complete -- 0 errors, 0 warnings\r\n" +
                    "------ Build started: Project: Plc2 ------\r\n" +
                    @"C:\s\Sol\Plc2\POUs\MAIN.TcPOU(6) : error: Identifier 'bOld' not defined" + "\r\n" +
                    "Compile complete -- 1 errors, 0 warnings\r\nBuild complete -- 1 errors, 0 warnings : No download possible\r\n";
        var run = PlcEditTransaction.RunMessages(Panes(null), Panes(built));
        var result = PlcEditTransaction.Assess(PlcVerifyMode.Build, false, "a check before the write", baseline, true, run, true, ["MAIN"],
            @"C:\s\Sol\Plc1\POUs\MAIN.TcPOU", plcProjectDirectory: @"C:\s\Sol\Plc1");
        Assert.True(result.Passed);
        Assert.Empty(result.NewErrors);
        Assert.Contains(result.OtherNewErrors, e => e.Description.Contains("bOld"));
        Assert.Contains("other PLC projects", result.Note);
    }

    [Fact]
    public void The_plc_project_folder_is_the_nearest_folder_with_a_plcproj()
    {
        var root = Path.Combine(Path.GetTempPath(), "TwinCatMcp-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var pous = Directory.CreateDirectory(Path.Combine(root, "Plc1", "POUs", "Sub")).FullName;
            File.WriteAllText(Path.Combine(root, "Plc1", "Plc1.plcproj"), "<Project />");
            Assert.Equal(Path.Combine(root, "Plc1"), PlcEditTransaction.PlcProjectDirectoryOf(Path.Combine(pous, "MAIN.TcPOU")));
            Assert.Null(PlcEditTransaction.PlcProjectDirectoryOf(Path.Combine(root, "MAIN.TcPOU")));
            Assert.Null(PlcEditTransaction.PlcProjectDirectoryOf(null));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Run_messages_take_the_error_list_after_and_the_text_each_pane_gained()
    {
        var before = new PlcIdeMessageSnapshot([], new Dictionary<string, string> { ["Build"] = "x: error : old\n" }, []);
        var after = new PlcIdeMessageSnapshot([new BuildErrorInfo("Error", "listed", "Plc1", "f.TcPOU", 3)],
            new Dictionary<string, string> { ["Build"] = "x: error : old\ny: error : new\n" }, []);
        var run = PlcEditTransaction.RunMessages(before, after);
        Assert.Equal(["listed", "y: error : new"], run.Select(m => m.Description));
        Assert.Equal(2, PlcEditTransaction.StandingMessages(after).Count(m => m.Source == "Build"));
    }

    // ---- Error List and output pane shapes measured on 4024.78 and 4026.27 (docs/GRAPHICAL_PROBES.md, section 15) ----
    // The Error List of an automation-launched XAE stayed empty on both builds; every message came from the Build pane.
    // CheckAllObjects appends to the Build pane; a build clears it first. 4026 lines carry an error code, 4024 lines do not.

    private const string Edit = @"C:\s\Scratch\Plc1\POUs\PRG_Edit.TcPOU";
    private const string Other = @"C:\s\Scratch\Plc1\POUs\PRG_Other.TcPOU";

    private static string Line(string file, int line, string code, string text) => $"{file}({line}) : error: {code}{text}\r\n";

    private static string OtherErrors(string code1, string code2)
        => Line(Other, 6, code1, "Cannot convert type 'Unknown type: 'bMissing'' to type 'BOOL'") + Line(Other, 6, code2, "Identifier 'bMissing' not defined");

    private static string EditErrors(string code1, string code2, string code3, string name, string expression)
        => Line(Edit, 8, code1, $"Cannot convert type 'Unknown type: '{expression}'' to type 'BOOL'") +
           Line(Edit, 8, code2, $"Unknown type: '{name}'") + Line(Edit, 8, code3, $"Identifier '{name}' not defined");

    private static string Check4024(string errors, int count) => errors + $"Compile complete -- {count} errors, 0 warnings\r\n";

    private static PlcIdeMessageSnapshot Panes(string? build, string twinCat = "")
    {
        var panes = new Dictionary<string, string> { ["TwinCAT"] = twinCat };
        if (build is not null)
            panes["Build"] = build;
        return new PlcIdeMessageSnapshot([], panes, []);
    }

    private static readonly string[] Names = ["PRG_Edit"];

    [Fact]
    public void On_4024_the_check_output_arrives_after_the_call_and_the_run_is_complete_only_with_its_summary()
    {
        var before = Panes(null);
        // Read right after CheckAllObjects returned false: no Build pane yet (4024).
        Assert.False(PlcEditTransaction.RunComplete(before, Panes(null), verdict: false));
        // The error lines without the summary line: still coming.
        Assert.False(PlcEditTransaction.RunComplete(before, Panes(OtherErrors("", "")), verdict: false));
        // A summary that counts more errors than the lines that arrived: still coming.
        Assert.False(PlcEditTransaction.RunComplete(before, Panes(Line(Other, 6, "", "Identifier 'bMissing' not defined") + "Compile complete -- 2 errors, 0 warnings\r\n"), verdict: false));
        // A few seconds later: the lines and the summary.
        Assert.True(PlcEditTransaction.RunComplete(before, Panes(Check4024(OtherErrors("", ""), 2)), verdict: false));
        // A check that passed needs no output.
        Assert.True(PlcEditTransaction.RunComplete(before, Panes(null), verdict: true));
        // An interactive XAE fills the Error List instead.
        Assert.True(PlcEditTransaction.RunComplete(before,
            new PlcIdeMessageSnapshot([new BuildErrorInfo("Error", "Identifier 'bMissing' not defined", "Plc1", Other, 6)], new Dictionary<string, string>(), []), verdict: false));
    }

    [Fact]
    public void On_4024_an_old_error_elsewhere_is_not_new_when_the_baseline_waited_for_its_messages()
    {
        // The baseline check: the pane gained PRG_Other's two errors.
        var baselineBefore = Panes(null);
        var baselineAfter = Panes(Check4024(OtherErrors("", ""), 2));
        Assert.True(PlcEditTransaction.RunComplete(baselineBefore, baselineAfter, false));
        var baseline = PlcEditTransaction.RunMessages(baselineBefore, baselineAfter);

        // The check after the write appends to the same pane.
        var runAfter = Panes(baselineAfter.Panes["Build"] + Check4024(OtherErrors("", "") + EditErrors("", "", "", "bUndeclared", "(bExtra AND bUndeclared)"), 5));
        Assert.True(PlcEditTransaction.RunComplete(baselineAfter, runAfter, false));
        var run = PlcEditTransaction.RunMessages(baselineAfter, runAfter);

        var result = PlcEditTransaction.Assess(PlcVerifyMode.Check, false, "a check before the write", baseline, true, run, true, Names, Edit);
        Assert.False(result.Passed);
        Assert.Equal(3, result.NewErrors.Count);
        Assert.All(result.NewErrors, e => Assert.Contains("bUndeclared", e.Description));
        Assert.Empty(result.OtherNewErrors);
        Assert.Null(result.PossiblyPreExistingErrors);
    }

    [Fact]
    public void An_incomplete_baseline_makes_errors_of_the_object_possibly_old_and_starts_no_rollback()
    {
        // The defect measured on 4024: the baseline read saw nothing, and the late output of the baseline check
        // was in the pane delta of the check after the write.
        var baselineBefore = Panes(null);
        var baselineAfter = Panes(null);
        Assert.False(PlcEditTransaction.RunComplete(baselineBefore, baselineAfter, false));
        var baseline = PlcEditTransaction.RunMessages(baselineBefore, baselineAfter);
        Assert.Empty(baseline);

        var runAfter = Panes(Check4024(OtherErrors("", ""), 2) + Check4024(OtherErrors("", "") + EditErrors("", "", "", "bUndeclared", "(bExtra AND bUndeclared)"), 5));
        var run = PlcEditTransaction.RunMessages(baselineAfter, runAfter);

        var result = PlcEditTransaction.Assess(PlcVerifyMode.Check, false, "a check before the write", baseline, false, run, true, Names, Edit);
        Assert.Empty(result.NewErrors);
        Assert.Null(result.Passed);
        Assert.Equal(3, result.PossiblyPreExistingErrors!.Count);
        Assert.Contains("may be old", result.Note);
        // PRG_Other's errors are not of the object; the note says they may be old too.
        Assert.All(result.OtherNewErrors, e => Assert.Contains("bMissing", e.Description));
    }

    [Fact]
    public void On_4026_lines_carry_an_error_code_and_the_old_error_elsewhere_is_not_new()
    {
        var baselineBefore = Panes(null);
        var baselineAfter = Panes(OtherErrors("C0032: ", "C0046: ") + "Compile complete -- 2 errors, 0 warnings\r\n");
        Assert.True(PlcEditTransaction.RunComplete(baselineBefore, baselineAfter, false));
        var baseline = PlcEditTransaction.RunMessages(baselineBefore, baselineAfter);
        var runAfter = Panes(baselineAfter.Panes["Build"] + OtherErrors("C0032: ", "C0046: ") +
                             EditErrors("C0032: ", "C0077: ", "C0046: ", "bUndeclared", "(bExtra AND bUndeclared)") + "Compile complete -- 5 errors, 0 warnings\r\n");
        var run = PlcEditTransaction.RunMessages(baselineAfter, runAfter);
        var result = PlcEditTransaction.Assess(PlcVerifyMode.Check, false, "a check before the write", baseline, true, run,
            PlcEditTransaction.RunComplete(baselineAfter, runAfter, false), Names, Edit);
        Assert.False(result.Passed);
        Assert.Equal(3, result.NewErrors.Count);
        Assert.Empty(result.OtherNewErrors);
    }

    [Theory]
    [InlineData("", "", "", "Build complete -- 5 errors, 0 warnings : no download possible!", "Error: The operation could not be completed. Unspecified error")]
    [InlineData("C0032: ", "C0077: ", "C0046: ", "Build complete -- 5 errors, 0 warnings : No download possible", "Error: Unspecified error. (Exception from HRESULT: 0x80004005 (E_FAIL))")]
    public void A_build_is_compared_with_a_check_before_the_write(string c1, string c2, string c3, string summary, string projectError)
    {
        var codeA = c1;
        var codeB = c3;
        var baselineBefore = Panes(null);
        var baselineAfter = Panes(OtherErrors(codeA, codeB) + "Compile complete -- 2 errors, 0 warnings\r\n");
        var baseline = PlcEditTransaction.RunMessages(baselineBefore, baselineAfter);

        // The build clears the Build pane, compiles, and the TwinCAT project build adds an error line of its own.
        var built = "------ Build started: Project: Plc1, Configuration: Debug TwinCAT RT (x64) ------\r\n" +
                    EditErrors(c1, c2, c3, "bAlsoUndeclared", "(bA AND bAlsoUndeclared)") + OtherErrors(codeA, codeB) +
                    "Compile complete -- 5 errors, 0 warnings\r\n" + summary + "\r\n" +
                    "------ Build started: Project: Scratch, Configuration: Release TwinCAT RT (x64) ------\r\n" + projectError + "\r\n" +
                    "========== Build: 0 succeeded or up-to-date, 2 failed, 0 skipped ==========\r\n";
        var runAfter = Panes(built, "WRN | 'TwinCAT XAE': Project 'Plc1' build for platform 'TwinCAT RT (x64)' failed.\r\n");
        Assert.True(PlcEditTransaction.RunComplete(baselineAfter, runAfter, false));
        var run = PlcEditTransaction.RunMessages(baselineAfter, runAfter);
        var result = PlcEditTransaction.Assess(PlcVerifyMode.Build, false, "a check before the write", baseline, true, run, true, Names, Edit);
        Assert.False(result.Passed);
        Assert.True(result.Saved);
        Assert.Equal(3, result.NewErrors.Count);
        Assert.All(result.NewErrors, e => Assert.Contains("bAlsoUndeclared", e.Description));
        Assert.DoesNotContain(result.OtherNewErrors, e => e.Description.Contains("bMissing"));
        // The build's own failure line is explained by the compiler lines: it is not another new error.
        Assert.Empty(result.OtherNewErrors);

        // A clean edit: only the old error of PRG_Other fails the build. Before, its failure line was in OtherNewErrors.
        var cleanBuilt = "------ Build started: Project: Plc1, Configuration: Debug TwinCAT RT (x64) ------\r\n" + OtherErrors(codeA, codeB) +
                         "Compile complete -- 2 errors, 0 warnings\r\n" + summary + "\r\n" + projectError + "\r\n";
        var clean = PlcEditTransaction.Assess(PlcVerifyMode.Build, false, "a check before the write", baseline, true,
            PlcEditTransaction.RunMessages(baselineAfter, Panes(cleanBuilt)), true, Names, Edit);
        Assert.True(clean.Passed);
        Assert.Empty(clean.NewErrors);
        Assert.Empty(clean.OtherNewErrors);

        // A build that failed with no compiler line keeps its failure line: it is all there is to show.
        var bare = PlcEditTransaction.Assess(PlcVerifyMode.Build, false, "a check before the write", [], true,
            PlcEditTransaction.RunMessages(Panes(null), Panes(projectError + "\r\n")), true, Names, Edit);
        Assert.Single(bare.OtherNewErrors);
        Assert.StartsWith("Error:", bare.OtherNewErrors[0].Description);
    }

    [Theory]
    [InlineData("Error: The operation could not be completed. Unspecified error", true)]
    [InlineData("Error: Määrittämätön virhe. (Exception from HRESULT: 0x80004005 (E_FAIL))", true)]
    [InlineData(@"C:\s\Scratch\Plc1\POUs\PRG_Edit.TcPOU(8) : error: The operation could not be completed", false)]
    [InlineData("Error: Identifier 'bMissing' not defined", false)]
    public void The_build_failure_line_is_told_apart_from_compiler_lines(string line, bool failureLine)
        => Assert.Equal(failureLine, PlcEditTransaction.IsBuildFailureLine(new PlcIdeMessage("Build", "Error", line)));

    [Theory]
    [InlineData("", "Build complete -- 5 errors, 0 warnings : no download possible!", "Error: The operation could not be completed. Unspecified error")]
    [InlineData("C0046: ", "Build complete -- 5 errors, 0 warnings : No download possible", "Error: Unspecified error. (Exception from HRESULT: 0x80004005 (E_FAIL))")]
    public void A_failed_build_takes_its_errors_from_the_build_pane_when_the_error_list_is_empty(string code, string summary, string projectError)
    {
        // Measured on 4024 and 4026: the build_project result was Succeeded=false with no errors, because only the
        // Error List was read and it stays empty in an automation-launched XAE.
        var before = Panes("old text of a check\r\n" + Line(Other, 6, code, "Identifier 'bOld' not defined") + "Compile complete -- 1 errors, 0 warnings\r\n");
        var built = "------ Build started: Project: Plc1, Configuration: Debug TwinCAT RT (x64) ------\r\n" +
                    Line(Other, 6, code, "Identifier 'bMissing' not defined") + Line(Edit, 12, code, "Cannot convert type 'REAL' to type 'ANY_BIT'") +
                    "Compile complete -- 2 errors, 0 warnings\r\n" + summary + "\r\n" + projectError + "\r\n";
        var after = new PlcIdeMessageSnapshot([new BuildErrorInfo("Warning", "listed warning", null, null, 0)],
            new Dictionary<string, string> { ["Build"] = built, ["TwinCAT"] = "WRN | build failed\r\n" }, []);

        var errors = PlcEditTransaction.PaneBuildErrors(before, after);
        Assert.Equal(2, errors.Count);
        Assert.All(errors, e => Assert.Equal("Error", e.Severity));
        Assert.Equal(Other, errors[0].FileName);
        Assert.Equal(6, errors[0].Line);
        Assert.Contains("bMissing", errors[0].Description);
        Assert.Equal(Edit, errors[1].FileName);
        Assert.Equal(12, errors[1].Line);
        Assert.DoesNotContain(errors, e => e.Description.Contains("bOld"));

        // Only the failure line: it is the error shown.
        var bare = PlcEditTransaction.PaneBuildErrors(Panes(null), Panes(projectError + "\r\n"));
        Assert.Single(bare);
        Assert.Null(bare[0].FileName);
    }

    [Fact]
    public void Get_build_errors_takes_the_last_run_of_the_build_pane_when_the_error_list_is_empty()
    {
        // Two checks appended to the Build pane: only the second one's lines are the current errors.
        var pane = Check4024(OtherErrors("", ""), 2) + Check4024(Line(Edit, 8, "", "Identifier 'bNew' not defined"), 1);
        var errors = PlcEditTransaction.LastRunPaneErrors(Panes(pane, "error in a pane without a compiler run\r\n"));
        Assert.Single(errors);
        Assert.Contains("bNew", errors[0].Description);
        Assert.Equal(Edit, errors[0].FileName);
        Assert.Equal(8, errors[0].Line);

        // A build: the pane was cleared, and the compiler lines end with two summary lines in a row.
        var build = "------ Build started: Project: Plc1, Configuration: Debug TwinCAT RT (x64) ------\r\n" + OtherErrors("", "") +
                    "Compile complete -- 2 errors, 0 warnings\r\nBuild complete -- 2 errors, 0 warnings : no download possible!\r\n" +
                    "------ Build started: Project: Scratch, Configuration: Release TwinCAT RT (x64) ------\r\n" +
                    "Error: The operation could not be completed. Unspecified error\r\n" +
                    "========== Build: 0 succeeded or up-to-date, 2 failed, 0 skipped ==========\r\n";
        var built = PlcEditTransaction.LastRunPaneErrors(Panes(build));
        Assert.Equal(2, built.Count);
        Assert.All(built, e => Assert.Contains("bMissing", e.Description));

        // A check appended after that build: only the check's lines.
        var checkedAfter = PlcEditTransaction.LastRunPaneErrors(Panes(build + Check4024(Line(Edit, 8, "", "Identifier 'bNew' not defined"), 1)));
        Assert.Single(checkedAfter);
        Assert.Contains("bNew", checkedAfter[0].Description);

        // A pane that never had a summary line gives nothing; neither does a clean run.
        Assert.Empty(PlcEditTransaction.LastRunPaneErrors(Panes("text with an error word but no run\r\n")));
        Assert.Empty(PlcEditTransaction.LastRunPaneErrors(Panes(Check4024(OtherErrors("", ""), 2) + "Compile complete -- 0 errors, 0 warnings\r\n")));
    }

    [Fact]
    public void A_failed_run_without_all_its_messages_is_not_called_passed()
    {
        var before = Panes("");
        var result = PlcEditTransaction.Assess(PlcVerifyMode.Check, false, "a check before the write", [], true,
            PlcEditTransaction.RunMessages(before, Panes(null)), false, Names, Edit);
        Assert.Null(result.Passed);
        Assert.Contains("no messages", result.Note);
        Assert.Empty(result.NewErrors);

        // A run that passed with no messages passes.
        var passed = PlcEditTransaction.Assess(PlcVerifyMode.Check, true, "a check before the write", [], true, [], true, Names, Edit);
        Assert.True(passed.Passed);
        Assert.Null(passed.Note);
    }

    [Fact]
    public void The_persistence_note_says_a_build_saved_before_the_rollback()
    {
        Assert.Contains("persisted before the rollback", PlcEditTransaction.PersistenceNote(PlcVerifyMode.Build, rolledBack: true));
        Assert.Contains("does not save", PlcEditTransaction.PersistenceNote(PlcVerifyMode.Check, rolledBack: true));
        Assert.Contains("saved the project first", PlcEditTransaction.PersistenceNote(PlcVerifyMode.Build, rolledBack: false));
    }
}
