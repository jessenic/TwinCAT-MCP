using Xunit;

namespace TwinCatMcp.Source.Tests;

/// <summary>Refusal texts found during live acceptance: no doubled sentences or periods.</summary>
public sealed class AcceptanceMessageTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical", "3.1.4026.27");

    [Fact]
    public void A_rule_refusal_ends_with_one_period()
    {
        var body = File.ReadAllText(Path.Combine(Folder, "fbd-jump-label-return-eneno.xml"));
        var bad = body.Replace("</TypeList>", "<Type n=\"BogusArchiveType\">{11111111-2222-3333-4444-555555555555}</Type></TypeList>");
        var index = bad.IndexOf("cet=\"BoxTreeAssign\"", StringComparison.Ordinal);
        bad = bad[..index] + "cet=\"BogusArchiveType\"" + bad[(index + "cet=\"BoxTreeAssign\"".Length)..];

        var refusal = GraphicalWriteGuard.Check(body, bad, allowRemoval: 1).Refusal;

        Assert.NotNull(refusal);
        Assert.Contains("BogusArchiveType", refusal);
        Assert.DoesNotContain("..", refusal);
    }

    [Theory]
    [InlineData("3.1.4024.78")]
    [InlineData(null)]
    public void A_replace_refusal_does_not_say_nothing_was_imported_itself(string? version)
    {
        // The import appends "Nothing was imported." to every refusal; the refusal must not say it too.
        var (option, refusal) = PlcOpenConflictModes.Option("replace", version);

        Assert.Null(option);
        Assert.NotNull(refusal);
        Assert.DoesNotContain("Nothing was imported", refusal);
    }
}
