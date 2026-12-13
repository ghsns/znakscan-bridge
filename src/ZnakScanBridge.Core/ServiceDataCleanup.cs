using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ZnakScanBridge.Core;

/// <summary>
/// Deletes the service data folder (<c>C:\ProgramData\ZnakScanBridge</c>) on
/// uninstall. The service runs as LocalSystem and secures <c>Out</c>/<c>Processed</c>
/// for SYSTEM only, so a plain recursive delete from an elevated helper fails on
/// those children. The helper first resets ownership/ACL (managed API when possible,
/// <c>takeown</c>/<c>icacls</c> as a fallback) and only then removes the tree.
/// </summary>
public static class ServiceDataCleanup
{
    /// <summary>Upper bound for the recursive ACL pass; keeps a weird tree from hanging setup.</summary>
    public const int MaxEntries = 20000;

    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(120);

    public sealed record Outcome(bool Ok, bool Existed, int ResetEntries, string Message);

    /// <summary>
    /// Removes <paramref name="directory"/> with all children. A missing folder is a
    /// success (nothing to clean) and never throws.
    /// </summary>
    public static Outcome DeleteRecursive(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return new Outcome(false, false, 0, "папка данных не задана");

        string full;
        try
        {
            full = Path.GetFullPath(directory.Trim().Trim('"'));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new Outcome(false, false, 0, "некорректный путь к папке данных: " + ex.Message);
        }

        if (IsDriveRoot(full))
            return new Outcome(false, true, 0, "нельзя удалять корень диска");

        if (!Directory.Exists(full))
            return new Outcome(true, false, 0, "папки данных уже нет: " + full);

        var reset = ResetAccess(full);
        ClearReadOnly(full);

        if (TryDelete(full))
            return new Outcome(true, true, reset,
                "папка данных удалена: " + full +
                (reset > 0 ? $" (права сброшены у {reset} объектов)" : ""));

        // Some children are owned by SYSTEM (the service wrote Out/Processed).
        // Administrators hold SeTakeOwnership but the managed API does not enable it
        // automatically; takeown/icacls do, and they run fine from the elevated helper.
        var takeOwn = RunTool("takeown.exe",
            new[] { "/F", full, "/R", "/D", "Y", "/A" });
        var grant = RunTool("icacls.exe",
            new[] { full, "/grant", "*S-1-5-32-544:(OI)(CI)F", "/T", "/C", "/Q" });
        ClearReadOnly(full);

        if (TryDelete(full))
            return new Outcome(true, true, reset,
                "папка данных удалена после сброса владельца и прав: " + full);

        var detail = string.Join("; ", new[] { takeOwn, grant }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return new Outcome(false, true, reset,
            "не удалось удалить папку данных " + full +
            (detail.Length > 0 ? " (" + detail + ")" : "") +
            ". Удалите её вручную или запустите удаление от администратора.");
    }

    private static bool IsDriveRoot(string path)
    {
        var root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root) && string.Equals(
            path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Replaces the DACL on the folder and its children with full control for the
    /// current user, Administrators and SYSTEM. Returns the number of objects touched;
    /// individual failures are expected when an object belongs to SYSTEM and are
    /// handled by the takeown fallback in the caller.
    /// </summary>
    private static int ResetAccess(string root)
    {
        if (!OperatingSystem.IsWindows())
            return 0;

        var rules = BuildRules();
        if (rules.Count == 0)
            return 0;

        var applied = 0;
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0 && applied < MaxEntries)
        {
            var current = pending.Pop();

            if (TryApplyDirectory(current, rules))
                applied++;

            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateFileSystemEntries(current, "*",
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = false,
                        IgnoreInaccessible = true,
                        AttributesToSkip = 0,
                    });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var child in children)
            {
                if (applied >= MaxEntries)
                    break;

                try
                {
                    FileAttributes attributes;
                    try
                    {
                        attributes = File.GetAttributes(child);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // An explicit SYSTEM-only DACL may hide the type. Try both
                        // shapes: a directory that succeeds is walked further below,
                        // a file is re-secured in place.
                        if (TryApplyDirectory(child, rules))
                        {
                            applied++;
                            pending.Push(child);
                        }
                        else if (TryApplyFile(child, rules))
                        {
                            applied++;
                        }
                        continue;
                    }

                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (TryApplyDirectory(child, rules))
                            applied++;
                        pending.Push(child);
                    }
                    else if (TryApplyFile(child, rules))
                    {
                        applied++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Locked, gone, or owned by SYSTEM: the fallback pass handles it.
                }
            }
        }

        return applied;
    }

    private static bool TryApplyDirectory(
        string path, IReadOnlyList<(SecurityIdentifier Sid, FileSystemRights Rights)> rules)
    {
        try
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var (sid, rights) in rules)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    sid,
                    rights,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            new DirectoryInfo(path).SetAccessControl(security);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or
                                       IdentityNotMappedException or InvalidOperationException or
                                       PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static bool TryApplyFile(
        string path, IReadOnlyList<(SecurityIdentifier Sid, FileSystemRights Rights)> rules)
    {
        try
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var (sid, rights) in rules)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    sid, rights, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
            }

            new FileInfo(path).SetAccessControl(security);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or
                                       IdentityNotMappedException or InvalidOperationException or
                                       PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static List<(SecurityIdentifier Sid, FileSystemRights Rights)> BuildRules()
    {
        var rules = new List<(SecurityIdentifier, FileSystemRights)>();
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is { } user)
                rules.Add((user, FileSystemRights.FullControl));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Fall through to the well-known groups below.
        }

        rules.Add((new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl));
        rules.Add((new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl));
        return rules;
    }

    private static void ClearReadOnly(string root)
    {
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
            };
            foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", options))
            {
                try
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best effort: the delete below reports the real problem.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Runs a Windows tool; returns its exit status + short output for the log.</summary>
    private static string RunTool(string fileName, IReadOnlyList<string> arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in arguments)
                psi.ArgumentList.Add(argument);

            using var process = Process.Start(psi);
            if (process is null)
                return fileName + ": не запустился";

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit((int)ToolTimeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                return fileName + ": не ответил за " + ToolTimeout.TotalSeconds.ToString("0") + " с";
            }

            var output = (stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult())
                .Replace("\r", " ").Replace("\n", " ").Trim();
            if (process.ExitCode == 0)
                return "";

            if (output.Length > 300)
                output = output[..300] + "…";
            return $"{fileName}: код {process.ExitCode}" +
                   (output.Length > 0 ? " — " + output : "");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or
                                       InvalidOperationException)
        {
            return fileName + ": " + ex.Message;
        }
    }
}
