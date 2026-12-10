using System;
using System.Runtime.InteropServices;
using System.Text;

namespace FreeFlow.Services;

public class CredentialService
{
    private const string TargetName = "FreeFlow_GroqApiKey";
    private const uint CRED_TYPE_GENERIC = 1;
    private const uint CRED_PERSIST_LOCAL_MACHINE = 2;

    public void SaveApiKey(string apiKey)
    {
        apiKey = apiKey?.Trim() ?? "";

        if (string.IsNullOrEmpty(apiKey))
        {
            // Empty key means "remove it", not "store an empty blob".
            CredDelete(TargetName, CRED_TYPE_GENERIC, 0);
            return;
        }

        IntPtr blob = Marshal.StringToHGlobalUni(apiKey);
        try
        {
            var credential = new PCREDENTIAL
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = TargetName,
                CredentialBlobSize = (uint)Encoding.Unicode.GetByteCount(apiKey),
                CredentialBlob = blob,
                Persist = CRED_PERSIST_LOCAL_MACHINE
            };

            if (!CredWrite(ref credential, 0))
            {
                throw new InvalidOperationException($"Failed to write credential. Error code: {Marshal.GetLastWin32Error()}");
            }
        }
        finally
        {
            LocalFree(blob);
        }
    }

    public string? GetApiKey()
    {
        if (CredRead(TargetName, CRED_TYPE_GENERIC, 0, out var credentialPtr))
        {
            try
            {
                var credential = Marshal.PtrToStructure<PCREDENTIAL>(credentialPtr);
                if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0)
                    return null;

                var apiKey = Marshal.PtrToStringUni(credential.CredentialBlob, (int)credential.CredentialBlobSize / 2);
                return string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
            }
            finally
            {
                CredFree(credentialPtr);
            }
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PCREDENTIAL
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredWrite(ref PCREDENTIAL credential, uint flags);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredDelete(string target, uint type, uint reservedFlags);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void CredFree(IntPtr buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
