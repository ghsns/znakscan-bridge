using Xunit;
using ZnakScanBridge.Core;

namespace ZnakScanBridge.App.Tests;

/// <summary>
/// Служба ставится одной кнопкой из вкладки «Настройки»; отдельного установщика
/// и ручных команд sc.exe у пользователя нет.
/// </summary>
public sealed class ServiceUiTests
{
    [Fact]
    public void SettingsTab_HasInstallAndUninstallButtons()
    {
        Sta.Run(() =>
        {
            using var env = new TestEnvironment();
            var form = env.Form!;

            Assert.NotNull(UiTree.Button(form, "Установить как службу…"));
            Assert.NotNull(UiTree.Button(form, "Удалить службу…"));
        });
    }

    [Fact]
    public void ServiceBootstrap_UsesLocalMachineScope_FreshConfig_AndPairingCodeFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "znakscan-service-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var pairCodePath = Path.Combine(root, "pairing-code.txt");

        try
        {
            var cli = CliOptions.ForService(configPath);
            using var app = new AppBootstrap(cli, oneCSettingsDirectory: root);

            Assert.True(app.Config.CreatedNew);
            Assert.Equal(DpapiScope.LocalMachine, app.Config.SecretScope);
            Assert.True(app.Config.Current.RelayEnabled, "a new service config must start with internet mode enabled");
            Assert.Equal(root, Path.GetDirectoryName(app.Config.Current.InDir));
            Assert.Equal(root, Path.GetDirectoryName(app.Config.Current.OutDir));

            Assert.True(File.Exists(pairCodePath));
            var code = File.ReadAllText(pairCodePath).Trim();
            Assert.Matches("^[0-9]{6}$", code);
            Assert.Equal(app.PairingCode.Current, code);

            app.Dispose();
            Assert.False(File.Exists(pairCodePath));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* test cleanup */ }
        }
    }
}
