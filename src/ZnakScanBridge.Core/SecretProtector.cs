using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace ZnakScanBridge.Core;

/// <summary>
/// DPAPI scope of a config secret. The tray keeps the historical per-user scope;
/// the Windows service runs as LocalSystem, which cannot read CurrentUser blobs,
/// so it encrypts with <see cref="LocalMachine"/>.
/// </summary>
public enum DpapiScope
{
    /// <summary>Only the Windows user that created the secret (tray/portable mode).</summary>
    CurrentUser,

    /// <summary>Any Windows user on this machine, LocalSystem included (service mode).</summary>
    LocalMachine,
}

/// <summary>
/// Protects secrets of <c>config.json</c> with DPAPI (CurrentUser by default): the
/// LAN token, the relay device secret and the relay session token/private key are no
/// longer readable plain text in a profile copy or backup. The service uses the
/// LocalMachine scope, otherwise LocalSystem could not decrypt its own config.
/// Old plain configs keep working and are encrypted on the next save.
/// </summary>
[SupportedOSPlatform("windows")]
public static class SecretProtector
{
    /// <summary>Marks an encrypted value, so legacy plain values stay recognizable.</summary>
    public const string Prefix = "dpapi:v1:";

    private const int CryptProtectUiForbidden = 0x1;
    private const int CryptProtectLocalMachine = 0x4;

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ZnakScanBridge.config.v1");

    public static bool IsProtected(string? value) =>
        value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>
    /// Encrypts a secret for the current Windows user or for the whole machine.
    /// Empty and already protected values are returned unchanged; on non-Windows
    /// the value is kept as is.
    /// </summary>
    public static string Protect(string? plain, DpapiScope scope = DpapiScope.CurrentUser)
    {
        if (string.IsNullOrEmpty(plain) || IsProtected(plain) || !OperatingSystem.IsWindows())
            return plain ?? "";

        try
        {
            var bytes = Encoding.UTF8.GetBytes(plain);
            var protectedBytes = ProtectBytes(bytes, scope);
            return Prefix + Convert.ToBase64String(protectedBytes);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or DllNotFoundException)
        {
            // Never lose the secret because DPAPI is unavailable; the caller may warn.
            return plain;
        }
    }

    /// <summary>
    /// Decrypts a stored secret. <paramref name="scope"/> must match the scope it was
    /// protected with for the service case: LocalSystem cannot read a CurrentUser blob,
    /// so service configs are protected with LocalMachine.
    /// Plain legacy values pass through unchanged. A value encrypted on another
    /// machine/user (or tampered with) returns false and a human-readable reason.
    /// </summary>
    public static bool TryUnprotect(
        string? stored,
        out string plain,
        out string? error,
        DpapiScope scope = DpapiScope.CurrentUser)
    {
        plain = stored ?? "";
        error = null;

        if (!IsProtected(stored))
            return true;

        if (!OperatingSystem.IsWindows())
        {
            error = "секрет зашифрован DPAPI, а приложение запущено не в Windows";
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(stored![Prefix.Length..]);
            plain = Encoding.UTF8.GetString(UnprotectBytes(bytes, scope));
            return true;
        }
        catch (FormatException)
        {
            error = "повреждённое значение";
            return false;
        }
        catch (CryptographicException ex)
        {
            error = "DPAPI не смог расшифровать: другой пользователь, компьютер или профиль (" + ex.Message + ")";
            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or PlatformNotSupportedException)
        {
            error = "DPAPI недоступен: " + ex.Message;
            return false;
        }
    }

    /// <summary>DPAPI flags for a scope; exposed for unit tests of the scope selection.</summary>
    internal static int FlagsFor(DpapiScope scope) =>
        CryptProtectUiForbidden |
        (scope == DpapiScope.LocalMachine ? CryptProtectLocalMachine : 0);

    private static byte[] ProtectBytes(byte[] data, DpapiScope scope)
    {
        var input = new DataBlob { cbData = data.Length };
        var entropy = new DataBlob { cbData = Entropy.Length };
        var inputHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            input.pbData = inputHandle.AddrOfPinnedObject();
            entropy.pbData = entropyHandle.AddrOfPinnedObject();

            if (!CryptProtectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero,
                    FlagsFor(scope), out var output))
                throw new CryptographicException(Marshal.GetLastWin32Error());

            return TakeOutput(output);
        }
        finally
        {
            inputHandle.Free();
            entropyHandle.Free();
        }
    }

    private static byte[] UnprotectBytes(byte[] data, DpapiScope scope)
    {
        var input = new DataBlob { cbData = data.Length };
        var entropy = new DataBlob { cbData = Entropy.Length };
        var inputHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            input.pbData = inputHandle.AddrOfPinnedObject();
            entropy.pbData = entropyHandle.AddrOfPinnedObject();

            if (!CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero,
                    FlagsFor(scope), out var output))
                throw new CryptographicException(Marshal.GetLastWin32Error());

            return TakeOutput(output);
        }
        finally
        {
            inputHandle.Free();
            entropyHandle.Free();
        }
    }

    private static byte[] TakeOutput(DataBlob output)
    {
        try
        {
            if (output.cbData <= 0 || output.pbData == IntPtr.Zero)
                return Array.Empty<byte>();

            var result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, output.cbData);
            return result;
        }
        finally
        {
            if (output.pbData != IntPtr.Zero)
                LocalFree(output.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
