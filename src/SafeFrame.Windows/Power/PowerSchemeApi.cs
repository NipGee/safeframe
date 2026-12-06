using System.ComponentModel;
using System.Runtime.InteropServices;
using SafeFrame.Core.Analysis;
using static SafeFrame.Windows.Native.NativeMethods;

namespace SafeFrame.Windows.Power;

/// <summary>Thin wrapper over the documented power scheme APIs in powrprof.dll.</summary>
public interface IPowerSchemeApi
{
    Guid GetActive();
    IReadOnlyList<PowerScheme> Enumerate();
    void SetActive(Guid scheme);
}

public sealed class PowerSchemeApi : IPowerSchemeApi
{
    public Guid GetActive()
    {
        var rc = PowerGetActiveScheme(IntPtr.Zero, out var ptr);
        if (rc != ERROR_SUCCESS) throw new Win32Exception((int)rc);
        try { return Marshal.PtrToStructure<Guid>(ptr); }
        finally { LocalFree(ptr); }
    }

    public IReadOnlyList<PowerScheme> Enumerate()
    {
        var result = new List<PowerScheme>();
        int size = Marshal.SizeOf<Guid>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            for (uint i = 0; ; i++)
            {
                uint len = (uint)size;
                var rc = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ACCESS_SCHEME, i, buffer, ref len);
                if (rc == ERROR_NO_MORE_ITEMS) break;
                if (rc != ERROR_SUCCESS) throw new Win32Exception((int)rc);
                var guid = Marshal.PtrToStructure<Guid>(buffer);
                result.Add(new PowerScheme(guid, ReadName(guid)));
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return result;
    }

    public void SetActive(Guid scheme)
    {
        var rc = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        if (rc != ERROR_SUCCESS) throw new Win32Exception((int)rc);
    }

    private static string ReadName(Guid scheme)
    {
        uint size = 0;
        var rc = PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
        if (rc != ERROR_SUCCESS || size == 0) return scheme.ToString();
        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            rc = PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buf, ref size);
            return rc == ERROR_SUCCESS ? Marshal.PtrToStringUni(buf) ?? scheme.ToString() : scheme.ToString();
        }
        finally { Marshal.FreeHGlobal(buf); }
    }
}
