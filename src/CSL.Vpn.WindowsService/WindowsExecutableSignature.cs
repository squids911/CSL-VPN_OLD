using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CSL.Vpn.WindowsService;

/// <summary>
/// Reads the Authenticode signer of a downloaded installer without executing it.
/// <see cref="WinVerifyTrust"/> validates the signature and its chain; the signer
/// certificate is then extracted from the file for subject comparison.
/// </summary>
internal static class WindowsExecutableSignature
{
    private const uint WinTrustActionGenericVerifyV2 = 0;
    private const uint WinTrustUiNone = 2;
    private const uint WinTrustRevokeNone = 1;
    private const uint WinTrustChoiceFile = 1;
    private const uint WinTrustStateActionVerify = 1;
    private const uint WinTrustStateActionClose = 2;
    private const uint WinTrustCacheOnlyUrlRetrieval = 0x1000;

    public static string? GetSignerSubject(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path))
        {
            return null;
        }

        var fileInfo = new WinTrustFileInfo
        {
            cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
            pcwszFilePath = path,
        };

        var fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        var dataPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustData>());
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);
            var trustData = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = WinTrustUiNone,
                fdwRevocationChecks = WinTrustRevokeNone,
                dwUnionChoice = WinTrustChoiceFile,
                pFile = fileInfoPtr,
                dwStateAction = WinTrustStateActionVerify,
                dwProvFlags = WinTrustCacheOnlyUrlRetrieval,
            };
            Marshal.StructureToPtr(trustData, dataPtr, false);

            // A constant cannot be passed by ref; WinVerifyTrust wants a pointer
            // to the action identifier.
            var action = WinTrustActionGenericVerifyV2;
            var result = WinVerifyTrust(InvalidHandle, ref action, dataPtr);
            try
            {
                // Any non-zero result (including TRUST_E_NOSIGNATURE and
                // TRUST_E_EXPLICIT_DISTRUST) means the binary must not be run.
                if (result != 0)
                {
                    return null;
                }
            }
            finally
            {
                // Release the WinTrust state allocated during verification.
                var closeData = Marshal.PtrToStructure<WinTrustData>(dataPtr);
                closeData.dwStateAction = WinTrustStateActionClose;
                Marshal.StructureToPtr(closeData, dataPtr, false);
                WinVerifyTrust(InvalidHandle, ref action, dataPtr);
            }

            return ReadSubject(path);
        }
        catch (Exception exception) when (exception is ExternalException or ArgumentException or IOException)
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(fileInfoPtr);
            Marshal.FreeHGlobal(dataPtr);
        }
    }

    private static string? ReadSubject(string path)
    {
        try
        {
#pragma warning disable SYSLIB0057 // CreateFromSignedFile is the only managed signer extraction API.
            using var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            return certificate.Subject;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static IntPtr InvalidHandle => new(-1);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref uint actionId, IntPtr data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
    }
}
