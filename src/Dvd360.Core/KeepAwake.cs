using System.Runtime.InteropServices;

namespace Dvd360.Core;

/// <summary>
/// Keeps Windows from going to sleep by itself while a long job runs (the screen may still turn off). Dispose it when
/// the job ends. Several can be held at once; sleep the user or DVD 360 asks for is not affected.
/// A power request belongs to its handle, not to a thread, so it survives awaits; it ends with the process at the latest.
/// </summary>
public sealed class KeepAwake : IDisposable
{
    private const int SystemRequired = 1, ExecutionRequired = 3;
    private static readonly IntPtr Invalid = new(-1);
    private IntPtr _handle = Invalid;

    /// <param name="reason">Shown by "powercfg /requests".</param>
    public KeepAwake(string reason)
    {
        try
        {
            var context = new ReasonContext { Version = 0, Flags = 1 /* simple string */, Reason = reason };
            _handle = PowerCreateRequest(ref context);
            if (_handle == Invalid || _handle == IntPtr.Zero) { _handle = Invalid; return; }
            IsActive = PowerSetRequest(_handle, SystemRequired);
            PowerSetRequest(_handle, ExecutionRequired); // for PCs with modern standby
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { /* the job matters more */ }
    }

    /// <summary>True while Windows honours the request.</summary>
    public bool IsActive { get; private set; }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, Invalid);
        IsActive = false;
        if (h != Invalid) CloseHandle(h); // also clears its requests
    }

    // REASON_CONTEXT: the union after the flags is as large as its "detailed" member
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version, Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string Reason;
        private readonly IntPtr _pad1, _pad2;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr PowerCreateRequest(ref ReasonContext context);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool PowerSetRequest(IntPtr request, int type);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
