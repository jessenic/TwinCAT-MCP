using TwinCatMcp.Hmi.Lifecycle;

namespace TwinCatMcp.Hmi.Tests.Lifecycle;

public sealed class HmiReferenceRewriterTests
{
    private const string Page =
        "<div id=\"Desktop\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiView\" data-tchmi-width=\"1366\">\r\n" +
        "  <div id=\"MainRegion\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiRegion\" data-tchmi-target-content=\"Pages/Motors.content\"></div>\r\n" +
        "  <div id=\"Other\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiRegion\" data-tchmi-target-content=\"Archive/Pages/Motors.content\"></div>\r\n" +
        "  <div id=\"Host1\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\" data-tchmi-target-user-control=\"/Controls/Motor.usercontrol\"></div>\r\n" +
        "  <div id=\"Text1\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiTextblock\" data-tchmi-text=\"%f%TcHmi.Functions.Beckhoff.Nav('Pages/Motors.content')%/f%\"></div>\r\n" +
        "  <div id=\"Button1\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiButton\" data-tchmi-text=\"Pages/Motors.content.bak\">\r\n" +
        "    <script data-tchmi-target-attribute=\"data-tchmi-trigger\" type=\"application/json\">\r\n" +
        "    [{\"event\":\"Button1.onPressed\",\"actions\":[{\"objectType\":\"WriteToSymbol\",\"symbolExpression\":\"%ctrl%MainRegion::TargetContent%/ctrl%\",\"value\":{\"objectType\":\"StaticValue\",\"value\":\"Pages/Motors.content\"}}]}]\r\n" +
        "    </script>\r\n" +
        "  </div>\r\n" +
        "</div>\r\n";

    [Fact]
    public void Rewrites_whole_urls_in_attributes_function_literals_and_trigger_json_only()
    {
        var result = HmiReferenceRewriter.Rewrite(Page, "Pages/Motors.content", "Pages/Machine/Drives.content");
        Assert.Equal(3, result.Rewritten);
        Assert.Equal(["MainRegion data-tchmi-target-content", "Text1 data-tchmi-text", "Button1 data-tchmi-trigger"], result.Places);
        var expected = Page
            .Replace("data-tchmi-target-content=\"Pages/Motors.content\"", "data-tchmi-target-content=\"Pages/Machine/Drives.content\"")
            .Replace("Nav('Pages/Motors.content')", "Nav('Pages/Machine/Drives.content')")
            .Replace("\"value\":\"Pages/Motors.content\"", "\"value\":\"Pages/Machine/Drives.content\"");
        Assert.Equal(expected, result.Text);
        // A longer path that only ends in the URL, and a name with more after it, stay.
        Assert.Contains("Archive/Pages/Motors.content", result.Text);
        Assert.Contains("Pages/Motors.content.bak", result.Text);
    }

    [Fact]
    public void Keeps_a_leading_slash_as_written()
    {
        var result = HmiReferenceRewriter.Rewrite(Page, "Controls/Motor.usercontrol", "Controls/Drive.usercontrol");
        Assert.Equal(1, result.Rewritten);
        Assert.Contains("data-tchmi-target-user-control=\"/Controls/Drive.usercontrol\"", result.Text);
        Assert.Equal(Page.Length + 0, result.Text.Length); // same length names: nothing else moved
    }

    [Fact]
    public void A_page_without_the_url_is_returned_unchanged()
    {
        var result = HmiReferenceRewriter.Rewrite(Page, "Pages/Pumps.content", "Pages/Valves.content");
        Assert.Equal(0, result.Rewritten);
        Assert.Same(Page, result.Text);
    }

    [Fact]
    public void Matching_ignores_case_like_the_server()
    {
        var result = HmiReferenceRewriter.Rewrite(Page.Replace("\"Pages/Motors.content\"></div>", "\"pages/motors.content\"></div>"), "Pages/Motors.content", "Pages/Drives.content");
        Assert.Contains("data-tchmi-target-content=\"Pages/Drives.content\"", result.Text);
    }

    [Theory]
    [InlineData("Pages/A&B.content")]
    [InlineData("Pages/A'B.content")]
    [InlineData("Pages/A B.content")]
    [InlineData("Pages/A%B.content")]
    public void Paths_that_need_escaping_are_rejected(string url)
        => Assert.NotNull(HmiReferenceRewriter.UnsafeUrlReason(url));

    [Fact]
    public void A_plain_path_is_safe() => Assert.Null(HmiReferenceRewriter.UnsafeUrlReason("Pages/Machine/Drive_2-a.content"));
}
