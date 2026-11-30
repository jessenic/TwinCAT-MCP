namespace TwinCatMcp.Hmi.Tests.Markup;

internal static class MarkupFixtures
{
    public static string PathOf(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Markup", name);

    /// <summary>The fixture with LF line endings, whatever git's autocrlf did to it on checkout.</summary>
    public static string Read(string name) => File.ReadAllText(PathOf(name)).Replace("\r\n", "\n");
}
