using System.Text.Json;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Tests.Project;

public class HmiServerConfigReaderTests
{
    [Fact]
    public void ReadsTheAllowedValues()
    {
        using var mini = new MiniProject();

        var config = HmiServerConfigReader.Read(mini.HmiDirectory);

        Assert.Empty(config.Issues);
        Assert.Equal(
            [new HmiAdsRuntime("PLC1", "192.168.99.1.1.1", 851, true, false), new HmiAdsRuntime("PLC2", "192.168.99.2.1.1", 852, false, true)],
            config.AdsRuntimes);
        Assert.Equal(
            [new HmiServerExtension("ADS", "ADS", true), new HmiServerExtension("TcHmiEventLogger", "TcHmiEventLogger", false)],
            config.Extensions);
        Assert.Equal(@"..\..\HMI\", config.VirtualDirectories["/"]);
        Assert.Equal(@"..\..\Packages\Beckhoff.TwinCAT.HMI.Framework.14.4.5\runtimes\native1.12-tchmi", config.VirtualDirectories["/Beckhoff.TwinCAT.HMI.Framework"]);
        Assert.Equal(2, config.VirtualDirectories.Count); // "/keys" has a secret-looking name
    }

    [Fact]
    public void NoSecretReachesAnyOutput()
    {
        using var mini = new MiniProject();
        var project = HmiProject.Load(mini.HmiprojPath);

        var json = JsonSerializer.Serialize(new
        {
            Server = HmiServerConfigReader.Read(mini.HmiDirectory),
            Project = new { project.Properties, project.Items, project.Folders, project.Config, project.Tsconfig, project.Packages, project.LoadIssues },
            Issues = project.CheckConsistency(),
        });

        // The fixture holds fake secrets ("FAKE-SECRET-...") in every place a real server config keeps them.
        Assert.DoesNotContain("FAKE-SECRET", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BEGIN", json, StringComparison.Ordinal);
        Assert.Contains("192.168.99.1.1.1", json, StringComparison.Ordinal); // the output is not simply empty
    }

    [Fact]
    public void SecretFilterMatchesKeyMaterialNames()
    {
        foreach (var name in new[] { "KEY", "KEYPASSWORD", "SELFSIGNEDROOTCAKEY", "CERTIFICATE", "CLIENTCERTIFICATES", "PASSWORD", "SALT", "SECRET", "TOKEN", "apiKey" })
            Assert.True(HmiServerConfigReader.IsSecret(name), name);
        foreach (var name in new[] { "NETID", "PORT", "ENABLED", "READ_ONLY", "KEEP_ALIVE", "VIRTUALDIRECTORIES", "EXTENSIONS" })
            Assert.False(HmiServerConfigReader.IsSecret(name), name);
    }

    [Fact]
    public void MissingAndBrokenFilesAreIssues()
    {
        using var mini = new MiniProject();
        mini.Delete(@"Server\ADS\ADS.Config.default.json");
        mini.Write(@"Server\TcHmiSrv\TcHmiSrv.Config.default.json", "{ \"KEY\": \"FAKE-SECRET-broken-tail ");

        var config = HmiServerConfigReader.Read(mini.HmiDirectory);

        Assert.Empty(config.AdsRuntimes);
        Assert.Empty(config.Extensions);
        Assert.Equal(["MISSING_SERVER_CONFIG", "INVALID_SERVER_CONFIG"], config.Issues.Select(i => i.Code));
        Assert.DoesNotContain("FAKE-SECRET", JsonSerializer.Serialize(config), StringComparison.Ordinal);
    }

    [HmiCorpusFact]
    public void RealProjectKeepsKeyMaterialOut()
    {
        var config = HmiServerConfigReader.Read(HmiCorpus.Project14);
        var json = JsonSerializer.Serialize(config);

        Assert.Empty(config.Issues);
        Assert.NotEmpty(config.AdsRuntimes);
        Assert.Contains(config.Extensions, e => e.Name == "ADS");
        Assert.True(config.VirtualDirectories.ContainsKey("/"));
        Assert.DoesNotContain("BEGIN", json, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", json, StringComparison.OrdinalIgnoreCase);
        Assert.True(json.Length < 4000, "Only the allow-listed values are returned.");
    }
}
