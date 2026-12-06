using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SafeFrame.Core.Games;
using static SafeFrame.Windows.Native.ProcessNative;

namespace SafeFrame.Windows.Games;

/// <summary>SHA-256 + Authenticode check (WinVerifyTrust, no network revocation lookups).</summary>
public sealed class ExecutableInspector : IExecutableInspector
{
    public ExecutableIdentity Inspect(string validatedFullPath)
    {
        string hash;
        long size;
        using (var fs = new FileStream(validatedFullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
        {
            size = fs.Length;
            hash = Convert.ToHexString(SHA256.HashData(fs));
        }
        var valid = VerifySignature(validatedFullPath);
        var (name, subject) = valid ? SignerNames(validatedFullPath) : (null, null);
        return new ExecutableIdentity
        {
            FullPath = validatedFullPath, Sha256 = hash, SizeBytes = size,
            SignatureValid = valid, Signer = name, SignerSubject = subject,
        };
    }

    private static bool VerifySignature(string path)
    {
        var fileInfo = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = path };
        var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, pFile, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2, fdwRevocationChecks = 0, dwUnionChoice = 1, pFile = pFile,
                dwStateAction = 1, dwProvFlags = 0x1000,
            };
            var action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
            var rc = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            data.dwStateAction = 2; // close state
            WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            return rc == 0;
        }
        finally
        {
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFile);
            Marshal.FreeHGlobal(pFile);
        }
    }

    private static (string? Name, string? Subject) SignerNames(string path)
    {
        try
        {
#pragma warning disable SYSLIB0057 // Reads the embedded signer certificate; trust was already verified above.
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            return (cert.GetNameInfo(X509NameType.SimpleName, false), cert.Subject);
        }
        catch (CryptographicException) { return (null, null); }
    }
}
