using Xunit;

namespace ZnakScanBridge.App.Tests;

public sealed class SendToIntegrationTests
{
    [Fact]
    public void Install_WritesAShortcutWithTheSendTaskArgument()
    {
        Sta.Run(() =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "znakscan-sendto-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            try
            {
                var exe = Path.Combine(dir, "ZnakScanBridge.exe");
                File.WriteAllText(exe, "");

                Assert.True(SendToIntegration.InstallInto(dir, exe, out var error), error);
                var link = Path.Combine(dir, SendToIntegration.ShortcutName);
                Assert.True(File.Exists(link));

                Assert.Equal(Path.GetFullPath(exe), Path.GetFullPath(SendToIntegration.ReadTarget(link)!));
                Assert.Equal("--send-task", SendToIntegration.ReadArguments(link));

                Assert.True(SendToIntegration.RemoveFrom(dir, out _));
                Assert.False(File.Exists(link));
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* test cleanup */ }
            }
        });
    }
}
