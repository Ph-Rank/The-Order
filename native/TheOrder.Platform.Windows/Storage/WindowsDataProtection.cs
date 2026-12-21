using System.Runtime.InteropServices;
using System.Text.Json;
using System.Security.Cryptography;

namespace TheOrder.Platform.Windows;

internal static class WindowsDataProtection
{
    internal static byte[] EncryptAndClear(byte[] plaintext, int maximum = int.MaxValue)
    {
        try
        {
            if (plaintext.Length > maximum) throw new CryptographicException();
            return Protect(plaintext, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    internal static T? ReadJson<T>(byte[] encrypted, JsonSerializerOptions? options = null)
    {
        var plain = Protect(encrypted, false);
        try
        {
            return JsonSerializer.Deserialize<T>(plain, options);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal static byte[] Protect(byte[] bytes, bool encrypt)
    {
        var input = new Blob { Length = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        Blob output = default;
        try
        {
            Marshal.Copy(bytes, 0, input.Data, bytes.Length);
            bool ok = encrypt ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new CryptographicException();
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            Clear(input);
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != IntPtr.Zero)
            {
                Clear(output);
                LocalFree(output.Data);
            }
        }
    }

    // The native allocation remains owned until after this non-elidable wipe.
    private static unsafe void Clear(Blob buffer) =>
        CryptographicOperations.ZeroMemory(new Span<byte>(buffer.Data.ToPointer(), buffer.Length));

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Length;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
