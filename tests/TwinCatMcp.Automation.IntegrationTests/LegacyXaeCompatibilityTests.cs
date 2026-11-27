using TwinCatMcp.Automation;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

public class LegacyXaeCompatibilityTests
{
    [Theory]
    [InlineData(615, 0, "Gvl")]
    [InlineData(602, 0, "Program")]
    [InlineData(606, 0, "Struct")]
    [InlineData(609, 0, "Method")]
    [InlineData(613, 0, "PropertyGet")]
    [InlineData(656, 0, "LibraryReference")]
    [InlineData(657, 0, "PlaceholderReference")]
    [InlineData(651, 0, "ExternalType")]
    [InlineData(601, 0, "Folder")]
    [InlineData(619, 0, "Visualization")]
    [InlineData(625, 0, "GlobalTextList")]
    [InlineData(628, 0, "ImagePool")]
    [InlineData(5, 9099, "Other(9099)")]
    public void PlcKindsUseItemTypeWithoutBreakingIoSubtypes(int type, int subtype, string kind)
        => Assert.Equal(kind, XaeShellSession.DescribeTreeItemKind(type, subtype));

    [Theory]
    [InlineData("<NWL><XmlArchive><Data/></XmlArchive></NWL>", "FBD")]
    [InlineData("<NWL><XmlArchive><Data><o><v n=\"DefaultViewMode\">\"Ld\"</v></o></Data></XmlArchive></NWL>", "LD")]
    [InlineData("\r\n  <SFC><XmlArchive/></SFC>", "SFC")]
    [InlineData("<CFC/>", "CFC")]
    [InlineData("nOut := nIn + 1;", null)]
    [InlineData("// a < b comparison\r\nIF a < b THEN x := 1; END_IF", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void GraphicalImplementationsAreRecognisedByTheirXmlRoot(string? text, string? expected)
        => Assert.Equal(expected, XaeShellSession.GraphicalLanguage(text));

    [Fact]
    public void BuildSelectionMatchesConfigurationAndPlatformInsteadOfFirstName()
    {
        (string, string)[] choices = [("Release", "TwinCAT RT (x64)"), ("Release", "TwinCAT CE7 (ARMV7)"), ("Debug", "TwinCAT CE7 (ARMV7)")];
        Assert.Equal(2, SolutionConfigurationSelection.Select("Release|TwinCAT CE7 (ARMV7)", choices));
        Assert.Equal(3, SolutionConfigurationSelection.Select("Debug", choices));
        Assert.Throws<ArgumentException>(() => SolutionConfigurationSelection.Select("Release", choices));
        Assert.Throws<ArgumentException>(() => SolutionConfigurationSelection.Select("Release|Missing", choices));
        Assert.Throws<ArgumentException>(() => SolutionConfigurationSelection.Select("Release||x86", choices));
    }
}
