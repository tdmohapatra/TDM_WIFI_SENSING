using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace StarSensing.Launcher;

/// <summary>
/// Local secret storage using Windows DPAPI (CurrentUser scope) via crypt32.dll with restricted file ACLs.
/// Passwords are never saved in plaintext .env or appsettings.json files and never logged.
/// </summary>
public static class SecretStore
{
    private static readonly string SecretDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StarSensing");

    private static readonly string SqlPwdPath = Path.Combine(SecretDir, "sql_pwd.dpapi");

    public static void SaveSqlPassword(string password)
    {
        Directory.CreateDirectory(SecretDir);
        byte[] plain = Encoding.UTF8.GetBytes(password);
        byte[] protectedBytes = Protect(plain);
        Array.Clear(plain, 0, plain.Length);

        File.WriteAllBytes(SqlPwdPath, protectedBytes);
        RestrictToCurrentUser(SqlPwdPath);
    }

    public static string? LoadSqlPassword()
    {
        if (!File.Exists(SqlPwdPath)) return null;
        try
        {
            byte[] encrypted = File.ReadAllBytes(SqlPwdPath);
            byte[] plain = Unprotect(encrypted);
            string result = Encoding.UTF8.GetString(plain);
            Array.Clear(plain, 0, plain.Length);
            return result;
        }
        catch
        {
            return null;
        }
    }

    public static bool HasSavedSqlPassword => File.Exists(SqlPwdPath);

    public static void ClearSqlPassword()
    {
        try { if (File.Exists(SqlPwdPath)) File.Delete(SqlPwdPath); } catch { }
    }

    private static void RestrictToCurrentUser(string path)
    {
        try
        {
            var user = WindowsIdentity.GetCurrent().User;
            if (user == null) return;
            var fi = new FileInfo(path);
            var acl = new FileSecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
            fi.SetAccessControl(acl);
        }
        catch { /* Best effort on restricted filesystems */ }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] Protect(byte[] input)
    {
        var inBlob = new DATA_BLOB { cbData = input.Length, pbData = Marshal.AllocHGlobal(input.Length) };
        try
        {
            Marshal.Copy(input, 0, inBlob.pbData, input.Length);
            if (!CryptProtectData(ref inBlob, "StarSensingSql", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                throw new InvalidOperationException("DPAPI CryptProtectData failed.");
            try
            {
                var output = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, output, 0, outBlob.cbData);
                return output;
            }
            finally { LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.pbData); }
    }

    private static byte[] Unprotect(byte[] input)
    {
        var inBlob = new DATA_BLOB { cbData = input.Length, pbData = Marshal.AllocHGlobal(input.Length) };
        try
        {
            Marshal.Copy(input, 0, inBlob.pbData, input.Length);
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                throw new InvalidOperationException("DPAPI CryptUnprotectData failed.");
            try
            {
                var output = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, output, 0, outBlob.cbData);
                return output;
            }
            finally { LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.pbData); }
    }
}
