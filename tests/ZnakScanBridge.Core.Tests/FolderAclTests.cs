using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;

namespace ZnakScanBridge.Core.Tests;

public sealed class FolderAclTests
{
    private static bool Windows => OperatingSystem.IsWindows();

    [Fact]
    public void Rules_ContainCurrentUserAndSystem()
    {
        if (!Windows)
            return;

        var rules = FolderAcl.BuildRules(null);
        var sids = rules.Select(r => r.Sid.Value).ToArray();

        using var identity = WindowsIdentity.GetCurrent();
        Assert.Contains(identity.User!.Value, sids);
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value, sids);
        Assert.Equal(2, rules.Count);
    }

    [Fact]
    public void UnknownGroup_IsIgnored()
    {
        Assert.Null(FolderAcl.ResolveGroup(""));
        Assert.Null(FolderAcl.ResolveGroup("ZnakScan-NoSuchGroup-" + Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public void Apply_RemovesUsersAndEveryone()
    {
        if (!Windows)
            return;

        using var temp = new TempDir();
        var folder = temp.Combine("Out");
        Directory.CreateDirectory(folder);
        var child = Path.Combine(folder, "result_task.csv");
        File.WriteAllText(child, "code;name\n0104;Демо\n");

        var outcome = FolderAcl.Apply(folder);

        Assert.True(outcome.Ok, outcome.Message);
        Assert.True(outcome.Entries >= 2);

        var directorySecurity = new DirectoryInfo(folder).GetAccessControl();
        var rules = directorySecurity.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow)
            .ToArray();

        Assert.NotEmpty(rules);
        var sids = rules.Select(r => r.IdentityReference.Value).ToHashSet();
        using var identity = WindowsIdentity.GetCurrent();
        Assert.Contains(identity.User!.Value, sids);
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value, sids);
        Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null).Value, sids);
        Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.WorldSid, null).Value, sids);

        var fileSecurity = new FileInfo(child).GetAccessControl();
        var fileRules = fileSecurity.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(r => r.IdentityReference.Value)
            .ToHashSet();
        Assert.Contains(identity.User!.Value, fileRules);
        Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null).Value, fileRules);
    }

    [Fact]
    public void DriveRoot_IsNeverSecured()
    {
        if (!Windows)
            return;

        var root = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.False(FolderAcl.Apply(root).Ok);
    }
}
