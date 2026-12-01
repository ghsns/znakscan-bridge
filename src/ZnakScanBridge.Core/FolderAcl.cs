using System.Security.AccessControl;
using System.Security.Principal;

namespace ZnakScanBridge.Core;

/// <summary>
/// Restricts the folders that hold marking codes (Out, Processed) to the current
/// user and SYSTEM, with an optional extra group for the 1С service account.
/// Inheritance from the parent folder is removed, so «Пользователи» and
/// «Проверенные пользователи» lose access. Existing children are re-secured too,
/// which matters when the folders already contain real codes.
/// </summary>
public static class FolderAcl
{
    /// <summary>Upper bound for the recursive pass; Out is pruned by retention anyway.</summary>
    public const int MaxEntries = 5000;

    public sealed record Outcome(bool Ok, string Message, int Entries);

    public static Outcome Apply(string? directory, string? extraGroup = null, bool recursive = true)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return new Outcome(false, "каталог не задан", 0);

        if (!OperatingSystem.IsWindows())
            return new Outcome(false, "ACL поддерживается только в Windows", 0);

        string full;
        try
        {
            full = Path.GetFullPath(directory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new Outcome(false, $"некорректный путь: {ex.Message}", 0);
        }

        if (!Directory.Exists(full))
            return new Outcome(false, $"каталог не найден: {full}", 0);

        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(
                full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            return new Outcome(false, "нельзя менять права на корень диска", 0);

        try
        {
            var rules = BuildRules(extraGroup);
            if (rules.Count == 0)
                return new Outcome(false, "не удалось определить текущего пользователя", 0);

            var directories = new DirectorySecurity();
            directories.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var (sid, rights) in rules)
            {
                directories.AddAccessRule(new FileSystemAccessRule(
                    sid,
                    rights,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            new DirectoryInfo(full).SetAccessControl(directories);

            var count = 1;
            if (recursive)
                count += ApplyToChildren(full, rules, MaxEntries);

            var message = $"права обновлены: {full}" +
                          (string.IsNullOrWhiteSpace(extraGroup) ? "" : $" (+{extraGroup.Trim()})") +
                          $", объектов: {count}";
            return new Outcome(true, message, count);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or
                                       IdentityNotMappedException or ArgumentException or
                                       InvalidOperationException or PlatformNotSupportedException)
        {
            return new Outcome(false, $"не удалось изменить права: {ex.Message}", 0);
        }
    }

    /// <summary>
    /// Rules for the folder and its children: current user and SYSTEM get full
    /// control, the optional 1С group gets modify (write + read + delete).
    /// </summary>
    internal static List<(SecurityIdentifier Sid, FileSystemRights Rights)> BuildRules(string? extraGroup)
    {
        var rules = new List<(SecurityIdentifier, FileSystemRights)>();

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User;
        if (user is not null)
            rules.Add((user, FileSystemRights.FullControl));

        rules.Add((new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl));

        var group = ResolveGroup(extraGroup);
        if (group is not null)
            rules.Add((group, FileSystemRights.Modify));

        return rules;
    }

    /// <summary>Resolves «DOMAIN\Group» / «Group» to a SID; null when not configured or unknown.</summary>
    public static SecurityIdentifier? ResolveGroup(string? group)
    {
        if (string.IsNullOrWhiteSpace(group))
            return null;

        try
        {
            var account = new NTAccount(group.Trim());
            return (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or ArgumentException or SystemException)
        {
            return null;
        }
    }

    private static int ApplyToChildren(
        string root,
        IReadOnlyList<(SecurityIdentifier Sid, FileSystemRights Rights)> rules,
        int maxEntries)
    {
        var applied = 0;
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0 && applied < maxEntries)
        {
            var current = pending.Pop();
            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateFileSystemEntries(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var child in children)
            {
                if (applied >= maxEntries)
                    break;

                try
                {
                    if (Directory.Exists(child))
                    {
                        var security = new DirectorySecurity();
                        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                        foreach (var (sid, rights) in rules)
                        {
                            security.AddAccessRule(new FileSystemAccessRule(
                                sid, rights,
                                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                                PropagationFlags.None,
                                AccessControlType.Allow));
                        }

                        new DirectoryInfo(child).SetAccessControl(security);
                        pending.Push(child);
                    }
                    else
                    {
                        var security = new FileSecurity();
                        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                        foreach (var (sid, rights) in rules)
                        {
                            security.AddAccessRule(new FileSystemAccessRule(
                                sid, rights,
                                InheritanceFlags.None,
                                PropagationFlags.None,
                                AccessControlType.Allow));
                        }

                        new FileInfo(child).SetAccessControl(security);
                    }

                    applied++;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
                {
                    // Locked or already gone: the parent's inheritance covers new files.
                }
            }
        }

        return applied;
    }
}
