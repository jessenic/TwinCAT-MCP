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
    public void Run_messages_take_the_error_list_after_and_the_text_each_pane_gained()
    {
        var before = new PlcIdeMessageSnapshot([], new Dictionary<string, string> { ["Build"] = "x: error : old\n" }, []);
        var after = new PlcIdeMessageSnapshot([new BuildErrorInfo("Error", "listed", "Plc1", "f.TcPOU", 3)],
            new Dictionary<string, string> { ["Build"] = "x: error : old\ny: error : new\n" }, []);
        var run = PlcEditTransaction.RunMessages(before, after);
        Assert.Equal(["listed", "y: error : new"], run.Select(m => m.Description));
        Assert.Equal(2, PlcEditTransaction.StandingMessages(after).Count(m => m.Source == "Build"));
    }

    [Fact]
    public void The_persistence_note_says_a_build_saved_before_the_rollback()
    {
        Assert.Contains("persisted before the rollback", PlcEditTransaction.PersistenceNote(PlcVerifyMode.Build, rolledBack: true));
        Assert.Contains("does not save", PlcEditTransaction.PersistenceNote(PlcVerifyMode.Check, rolledBack: true));
        Assert.Contains("saved the project first", PlcEditTransaction.PersistenceNote(PlcVerifyMode.Build, rolledBack: false));
    }
}
