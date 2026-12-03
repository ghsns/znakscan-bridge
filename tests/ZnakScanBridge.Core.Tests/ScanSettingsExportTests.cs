using System.Text.Json;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class ScanSettingsExportTests
{
    [Fact]
    public void BuildJson_ContainsAddressKeyPortAndVersion()
    {
        var json = ScanSettingsExport.BuildJson(8737, "scan-key", "1.3.19");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("http://127.0.0.1:8737", root.GetProperty("address").GetString());
        Assert.Equal("scan-key", root.GetProperty("key").GetString());
        Assert.Equal(8737, root.GetProperty("port").GetInt32());
        Assert.Equal("1.3.19", root.GetProperty("version").GetString());
    }

    [Fact]
    public void BuildJson_UsesTheConfiguredPort()
    {
        var json = ScanSettingsExport.BuildJson(19000, "scan-key", "1.3.19");
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("http://127.0.0.1:19000", doc.RootElement.GetProperty("address").GetString());
    }

    [Fact]
    public void Write_CreatesUtf8WithoutBom()
    {
        using var temp = new TempDir();
        var path = temp.Combine("nested", "settings.json");

        var result = ScanSettingsExport.Write(path, 8737, "scan-key", "1.3.19");

        Assert.True(result.Ok, result.Message);
        Assert.Equal(path, result.Path);
        Assert.True(File.Exists(path));

        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("scan-key", doc.RootElement.GetProperty("key").GetString());
    }

    [Fact]
    public void Write_OverwritesTheExistingFile_AndLeavesNoTempFiles()
    {
        using var temp = new TempDir();
        var path = temp.Combine("settings.json");
        File.WriteAllText(path, "old settings");

        var result = ScanSettingsExport.Write(path, 8737, "scan-key", "1.3.19");

        Assert.True(result.Ok, result.Message);
        Assert.DoesNotContain("old settings", File.ReadAllText(path));
        var names = Directory.GetFiles(temp.Path, "*", SearchOption.AllDirectories)
            .Select(Path.GetFileName)
            .ToArray();
        Assert.Equal(new[] { "settings.json" }, names);
    }

    [Fact]
    public void Write_RequiresAPath()
    {
        var result = ScanSettingsExport.Write("   ", 8737, "scan-key", "1.3.19");

        Assert.False(result.Ok);
        Assert.Contains("путь", result.Message);
    }

    [Fact]
    public void Write_RequiresAKey()
    {
        using var temp = new TempDir();
        var path = temp.Combine("settings.json");

        var result = ScanSettingsExport.Write(path, 8737, "", "1.3.19");

        Assert.False(result.Ok);
        Assert.Contains("ключ", result.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Write_DoesNotPutTheKeyIntoTheFileName()
    {
        using var temp = new TempDir();
        var path = temp.Combine("settings.json");

        Assert.True(ScanSettingsExport.Write(path, 8737, "secret-scan-key", "1.3.19").Ok);

        var names = Directory.GetFileSystemEntries(temp.Path)
            .Select(Path.GetFileName)
            .ToArray();
        Assert.DoesNotContain(names, name =>
            name is not null && name.Contains("secret-scan-key", StringComparison.Ordinal));
    }
}
