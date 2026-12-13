using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

/// <summary>
/// Removing the service data folder must survive the ACL the service applies to
/// Out/Processed (SYSTEM only). A plain Directory.Delete fails there, so the helper
/// resets ownership/rights first and treats a missing folder as success.
/// </summary>
public sealed class ServiceDataCleanupTests
{
    private static bool Windows => OperatingSystem.IsWindows();

    [Fact]
    public void DeleteRecursive_ReportsMissingFolderAsSuccess()
    {
        using var temp = new TempDir();

        var result = ServiceDataCleanup.DeleteRecursive(temp.Combine("absent"));

        Assert.True(result.Ok, result.Message);
        Assert.False(result.Existed);
    }

    [Fact]
    public void DeleteRecursive_RejectsDriveRoot()
    {
        if (!Windows)
            return;

        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var result = ServiceDataCleanup.DeleteRecursive(root);

        Assert.False(result.Ok);
    }

    [Fact]
    public void DeleteRecursive_RemovesReadOnlyFilesAndSubfolders()
    {
        if (!Windows)
            return;

        using var temp = new TempDir();
        var data = temp.Combine("ServiceData");
        var processed = Path.Combine(data, "Processed");
        Directory.CreateDirectory(processed);
        var file = Path.Combine(processed, "result_task.csv");
        File.WriteAllText(file, "code;value\n");
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);

        var result = ServiceDataCleanup.DeleteRecursive(data);

        Assert.True(result.Ok, result.Message);
        Assert.False(Directory.Exists(data));
    }

    [Fact]
    public void DeleteRecursive_ResetsSystemOnlyAcl_AndDeletes()
    {
        if (!Windows)
            return;

        using var temp = new TempDir();
        var data = temp.Combine("ServiceData");
        var outDir = Path.Combine(data, "Out");
        var processed = Path.Combine(data, "Processed");
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(processed);
        File.WriteAllText(Path.Combine(outDir, "result.csv"), "code;value\n");
        File.WriteAllText(Path.Combine(processed, "task001.csv"), "code;value\n");

        var systemOnly = SystemOnlyDirectorySecurity();
        new DirectoryInfo(outDir).SetAccessControl(systemOnly);
        new DirectoryInfo(processed).SetAccessControl(systemOnly);
        foreach (var file in new[] { Path.Combine(outDir, "result.csv"), Path.Combine(processed, "task001.csv") })
            new FileInfo(file).SetAccessControl(SystemOnlyFileSecurity());

        var result = ServiceDataCleanup.DeleteRecursive(data);

        Assert.True(result.Ok, result.Message);
        Assert.False(Directory.Exists(data));
        Assert.Contains("удалена", result.Message);
    }

    private static DirectorySecurity SystemOnlyDirectorySecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    private static FileSecurity SystemOnlyFileSecurity()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }
}
