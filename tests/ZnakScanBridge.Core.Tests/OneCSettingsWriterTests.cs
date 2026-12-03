using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class OneCSettingsWriterTests
{
    private static bool Windows => OperatingSystem.IsWindows();

    [Fact]
    public void DefaultPath_IsNextToTheExecutable()
    {
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory);

        Assert.Equal(Path.Combine(exeDir!, OneCSettingsWriter.FileName), OneCSettingsWriter.DefaultPath);
    }

    [Fact]
    public void Write_CreatesAddressAndKeyWithoutBom()
    {
        using var temp = new TempDir();
        var path = temp.Combine("1c_scan_settings.txt");

        var result = OneCSettingsWriter.Write(path, 8737, "scan-key");

        Assert.True(result.Ok, result.Message);
        Assert.True(result.Changed);
        Assert.Equal(path, result.Path);
        var lines = File.ReadAllLines(path);
        Assert.Equal(new[] { "http://127.0.0.1:8737", "scan-key" }, lines);

        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
    }

    [Fact]
    public void Write_PreservesIntervalAndCursor()
    {
        using var temp = new TempDir();
        var path = temp.Combine("1c_scan_settings.txt");
        File.WriteAllText(path,
            "http://old:1\nold-key\n500\n42\nC:\\ZnakScan\\Bridge\\ZnakScanBridge.exe\n");

        var result = OneCSettingsWriter.Write(path, 19000, "new-key");

        Assert.True(result.Ok, result.Message);
        var lines = File.ReadAllLines(path);
        Assert.Equal(new[]
        {
            "http://127.0.0.1:19000",
            "new-key",
            "500",
            "42",
            @"C:\ZnakScan\Bridge\ZnakScanBridge.exe",
        }, lines);
    }

    [Fact]
    public void Write_IsIdempotent()
    {
        using var temp = new TempDir();
        var path = temp.Combine("1c_scan_settings.txt");

        var first = OneCSettingsWriter.Write(path, 8737, "scan-key");
        var content = File.ReadAllBytes(path);
        var second = OneCSettingsWriter.Write(path, 8737, "scan-key");

        Assert.True(first.Ok, first.Message);
        Assert.True(first.Changed);
        Assert.True(second.Ok, second.Message);
        Assert.False(second.Changed);
        Assert.Equal(content, File.ReadAllBytes(path));
    }

    [Fact]
    public void Write_UnavailableDirectory_ReturnsError()
    {
        using var temp = new TempDir();
        var blocker = temp.Combine("not-a-directory");
        File.WriteAllText(blocker, "file, not a folder");

        var result = OneCSettingsWriter.Write(Path.Combine(blocker, "1c_scan_settings.txt"), 8737, "key");

        Assert.False(result.Ok);
        Assert.Contains("не удалось", result.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(blocker));
    }

    [Fact]
    public void Write_RequiresPathAndKey()
    {
        using var temp = new TempDir();
        var path = temp.Combine("1c_scan_settings.txt");

        Assert.False(OneCSettingsWriter.Write("  ", 8737, "key").Ok);
        Assert.False(OneCSettingsWriter.Write(path, 8737, "").Ok);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Write_DoesNotChangeAcl()
    {
        if (!Windows)
            return;

        using var temp = new TempDir();
        var probe = temp.Combine("probe.txt");
        var path = temp.Combine("1c_scan_settings.txt");
        File.WriteAllText(probe, "probe");

        Assert.True(OneCSettingsWriter.Write(path, 8737, "scan-key").Ok);

        static string[] Rules(string file) =>
            new FileInfo(file).GetAccessControl()
                .GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Select(r =>
                    $"{r.IdentityReference.Value}|{r.FileSystemRights}|{r.AccessControlType}|{r.InheritanceFlags}")
                .OrderBy(v => v, StringComparer.Ordinal)
                .ToArray();

        Assert.Equal(Rules(probe), Rules(path));
    }

    [Fact]
    public void ReadTail_IgnoresTrailingNewline()
    {
        using var temp = new TempDir();
        var path = temp.Combine("settings.txt");
        File.WriteAllText(path, "a\nb\nc\nd\n");

        Assert.Equal(new[] { "c", "d" }, OneCSettingsWriter.ReadTail(path));
    }

    [Fact]
    public void Write_DoesNotPutTheKeyIntoTheFileName()
    {
        using var temp = new TempDir();
        var path = temp.Combine("1c_scan_settings.txt");

        Assert.True(OneCSettingsWriter.Write(path, 8737, "secret-scan-key").Ok);

        var names = Directory.GetFileSystemEntries(temp.Path).Select(Path.GetFileName).ToArray();
        Assert.DoesNotContain(names, name =>
            name is not null && name.Contains("secret-scan-key", StringComparison.Ordinal));
    }
}
