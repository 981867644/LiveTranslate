using System.Runtime.InteropServices;
using System.Text;

namespace LiveTranslate.Core;

/// <summary>
/// 使用 Windows DPAPI 以当前用户身份保护 API Key。
/// 加密后的数据只能在同一台机器、同一个 Windows 账户下解密，避免配置文件明文泄露。
/// 加密失败时中止保存，避免写入明文。
/// </summary>
public static class SecretProtector
{
    private const string Prefix = "dpapi:";

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, out string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    public static string Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain))
        {
            return string.Empty;
        }

        var bytes = Encoding.UTF8.GetBytes(plain);
        var input = new DataBlob { cbData = bytes.Length, pbData = Marshal.AllocHGlobal(bytes.Length) };
        Marshal.Copy(bytes, 0, input.pbData, bytes.Length);
        try
        {
            if (CryptProtectData(ref input, "LiveTranslate API Key", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output))
            {
                var protectedBytes = new byte[output.cbData];
                Marshal.Copy(output.pbData, protectedBytes, 0, output.cbData);
                LocalFree(output.pbData);
                return Prefix + Convert.ToBase64String(protectedBytes);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.pbData);
        }
        throw new InvalidOperationException("无法加密用户配置。");
    }

    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return string.Empty;
        }

        if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
        {
            // 兼容旧版本明文配置。
            return stored;
        }

        try
        {
            var bytes = Convert.FromBase64String(stored.Substring(Prefix.Length));
            var input = new DataBlob { cbData = bytes.Length, pbData = Marshal.AllocHGlobal(bytes.Length) };
            Marshal.Copy(bytes, 0, input.pbData, bytes.Length);
            try
            {
                if (CryptUnprotectData(ref input, out _, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output))
                {
                    var plainBytes = new byte[output.cbData];
                    Marshal.Copy(output.pbData, plainBytes, 0, output.cbData);
                    LocalFree(output.pbData);
                    return Encoding.UTF8.GetString(plainBytes);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(input.pbData);
            }
        }
        catch (Exception)
        {
            // 解密失败（换机器/换账户）时提示用户重新填写。
        }

        return string.Empty;
    }
}
