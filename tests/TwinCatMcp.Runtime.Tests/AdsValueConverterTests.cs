using System.Text.Json.Nodes;
using TwinCatMcp.Runtime;

namespace TwinCatMcp.Runtime.Tests;

public sealed class AdsValueConverterTests
{
    [Fact]
    public void Primitives_keep_their_json_types()
    {
        Assert.Equal("true", AdsValueConverter.ToJson(true)!.ToJsonString());
        Assert.Equal("61696", AdsValueConverter.ToJson(61696u)!.ToJsonString());
        Assert.Equal("-3", AdsValueConverter.ToJson((short)-3)!.ToJsonString());
        Assert.Equal("1.5", AdsValueConverter.ToJson(1.5)!.ToJsonString());
        Assert.Equal("\"3.10.2.0\"", AdsValueConverter.ToJson("3.10.2.0")!.ToJsonString());
        Assert.Null(AdsValueConverter.ToJson(null));
    }

    [Fact]
    public void Time_values_become_duration_strings()
        => Assert.Equal("\"00:00:03\"", AdsValueConverter.ToJson(TimeSpan.FromSeconds(3))!.ToJsonString());

    [Fact]
    public void Non_zero_based_arrays_are_enumerated()
    {
        // ADS returns ARRAY [1..4] OF INT as an Int16[*] with lower bound 1, which JsonSerializer rejects.
        var array = Array.CreateInstance(typeof(short), [4], [1]);
        for (var i = 1; i <= 4; i++)
            array.SetValue((short)(i * 10), i);

        var json = AdsValueConverter.ToJson(array);

        Assert.Equal("[10,20,30,40]", json!.ToJsonString());
    }

    [Fact]
    public void Byte_arrays_become_number_arrays_not_base64()
        => Assert.Equal("[1,2,255]", AdsValueConverter.ToJson(new byte[] { 1, 2, 255 })!.ToJsonString());

    [Fact]
    public void Unserializable_objects_fall_back_to_their_text()
    {
        // System.Text.Encoding is what broke struct reads: DynamicValue exposes one, and it can't be serialized.
        var json = AdsValueConverter.ToJson(new Holder(System.Text.Encoding.UTF8));

        Assert.IsAssignableFrom<JsonValue>(json);
        Assert.Contains("Holder", json!.ToJsonString());
    }

    private sealed record Holder(System.Text.Encoding Encoding);
}
