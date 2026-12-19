using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using IcarusStarlink.Core.Secrets;

namespace IcarusStarlink.Storage.Secrets;

/// <summary>
/// Secrets kept as files in one folder, each encrypted with Windows' DPAPI for the current Windows
/// user (crypt32.dll CryptProtectData), so only that user on that PC can read them back. Used when
/// Credential Manager refuses to store anything for the session (Win32 error 1312 on some PCs: a
/// policy that blocks saved credentials, or the Credential Manager service turned off). The file
/// name is a hash of the target, and the target is the DPAPI entropy, so a file copied under
/// another target's name doesn't decrypt.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiFileCredentialStore(string folder) : ICredentialStore
{
    private const int CryptProtectUiForbidden = 0x1;

    public void Save(string target, string secret)
    {
        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            var sealedBytes = Protect(plain, Entropy(target));
            Directory.CreateDirectory(folder);
            var path = PathFor(target);
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, sealedBytes);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public string? Read(string target)
    {
        var path = PathFor(target);
        if (!File.Exists(path))
        {
            return null;
        }

        byte[]? plain = null;
        try
        {
            plain = Unprotect(File.ReadAllBytes(path), Entropy(target));
            return plain is null ? null : Encoding.UTF8.GetString(plain);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (plain is not null)
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
    }

    public void Delete(string target)
    {
        try
        {
            File.Delete(PathFor(target));
        }
        catch (IOException)
        {
            // Best-effort, like Credential Manager's delete: a file that can't be removed now is overwritten by the next Save.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string PathFor(string target) =>
        Path.Combine(folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target))).ToLowerInvariant() + ".bin");

    private static byte[] Entropy(string target) => Encoding.UTF8.GetBytes("IcarusStarlink:" + target);

    private static byte[] Protect(byte[] plain, byte[] entropy)
    {
        if (!Run(plain, entropy, protect: true, out var result))
        {
            throw new InvalidOperationException($"Windows couldn't encrypt the secret (Win32 error {Marshal.GetLastWin32Error()}).");
        }

        return result;
    }

    /// <summary>Null when the file isn't this user's or was changed: nothing usable is stored.</summary>
    private static byte[]? Unprotect(byte[] sealedBytes, byte[] entropy) =>
        Run(sealedBytes, entropy, protect: false, out var result) ? result : null;

    private static bool Run(byte[] input, byte[] entropy, bool protect, out byte[] output)
    {
        output = [];
        var inHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        try
        {
            var inBlob = new DataBlob { Size = input.Length, Data = inHandle.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { Size = entropy.Length, Data = entropyHandle.AddrOfPinnedObject() };
            var outBlob = default(DataBlob);
            var ok = protect
                ? CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref outBlob);
            if (!ok)
            {
                return false;
            }

            try
            {
                output = new byte[outBlob.Size];
                Marshal.Copy(outBlob.Data, output, 0, outBlob.Size);
                return true;
            }
            finally
            {
                // The decrypted copy Windows handed back is cleared before it's freed, as WindowsCredentialStore does.
                for (var i = 0; i < outBlob.Size; i++)
                {
                    Marshal.WriteByte(outBlob.Data, i, 0);
                }

                LocalFree(outBlob.Data);
            }
        }
        finally
        {
            inHandle.Free();
            entropyHandle.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
