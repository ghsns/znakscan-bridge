using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>
/// Служба ставится через sc.exe/schtasks.exe; аргументы собираются чистыми
/// функциями, поэтому их можно проверить без реальной установки.
/// </summary>
public sealed class ServiceCommandTests
{
    private const string Exe = @"C:\Program Files\ZnakScan\ZnakScanBridge.exe";
    private const string Config = @"C:\ProgramData\ZnakScanBridge\config.json";

    [Fact]
    public void BinPath_QuotesExeAndConfig()
    {
        Assert.Equal(
            "\"C:\\Program Files\\ZnakScan\\ZnakScanBridge.exe\" --service --config " +
            "\"C:\\ProgramData\\ZnakScanBridge\\config.json\"",
            ServiceLayout.BuildBinPath(Exe, Config));
    }

    [Fact]
    public void CreateArguments_EscapeInnerQuotesForScExe()
    {
        var args = ServiceLayout.BuildCreateArguments(Exe, Config);

        Assert.Equal(
            "create ZnakScanBridge binPath= " +
            "\"\\\"C:\\Program Files\\ZnakScan\\ZnakScanBridge.exe\\\" --service --config " +
            "\\\"C:\\ProgramData\\ZnakScanBridge\\config.json\\\"\" " +
            "start= auto obj= LocalSystem DisplayName= \"ZnakScan Bridge\"",
            args);
        Assert.DoesNotContain("--config C:", args);
    }

    [Fact]
    public void RecoveryAndLifecycleCommands_UseTheServiceName()
    {
        Assert.Equal("description ZnakScanBridge \"" + ServiceLayout.Description + "\"",
            ServiceLayout.BuildDescriptionArguments());
        Assert.Equal(
            "failure ZnakScanBridge reset= 86400 actions= restart/60000/restart/60000/restart/60000",
            ServiceLayout.BuildFailureArguments());
        Assert.Equal("start ZnakScanBridge", ServiceLayout.BuildStartArguments());
        Assert.Equal("stop ZnakScanBridge", ServiceLayout.BuildStopArguments());
        Assert.Equal("delete ZnakScanBridge", ServiceLayout.BuildDeleteArguments());
        Assert.Equal("query ZnakScanBridge", ServiceLayout.BuildQueryArguments());
    }

    [Fact]
    public void NightlyRestartTask_StopsThenStartsTheService()
    {
        Assert.Equal(
            "/Create /RU SYSTEM /SC DAILY /ST 04:00 /TN \"ZnakScan Bridge restart\" " +
            "/TR \"cmd /c sc stop ZnakScanBridge & timeout /t 10 & sc start ZnakScanBridge\"",
            ServiceLayout.BuildRestartTaskCreateArguments());
        Assert.Equal("/Delete /TN \"ZnakScan Bridge restart\" /F",
            ServiceLayout.BuildRestartTaskDeleteArguments());
    }

    [Fact]
    public void HelperArguments_PointAtTheServiceConfig()
    {
        Assert.Equal("--install-service --config \"" + Config + "\"",
            ServiceLayout.BuildInstallHelperArguments(Config));
        Assert.Equal("--uninstall-service", ServiceLayout.UninstallHelperArguments);
    }

    [Fact]
    public void DefaultPaths_AreUnderProgramData()
    {
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        Assert.Equal(Path.Combine(common, "ZnakScanBridge"), ServiceLayout.DefaultDataDirectory);
        Assert.Equal(Path.Combine(common, "ZnakScanBridge", "config.json"),
            ServiceLayout.DefaultConfigPath);
    }

    [Fact]
    public void EnsureDataDirectory_GivesSystemAndAdminsFullControl_AndNoUsers()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDir();
        var dir = Path.Combine(temp.Path, "service-data");

        var result = ServiceLayout.EnsureDataDirectory(dir);

        Assert.True(result.Ok, result.Message);
        var security = new DirectoryInfo(dir).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);

        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow)
            .ToArray();

        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

        Assert.Contains(rules, r => r.IdentityReference.Equals(system) &&
                                    (r.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl);
        Assert.Contains(rules, r => r.IdentityReference.Equals(admins) &&
                                    (r.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl);
        Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(users));
    }
}
