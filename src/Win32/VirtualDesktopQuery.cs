using System;
using Nexus.Overlay.Media;
using Nexus.Overlay.WebView2;

namespace Nexus.Overlay.Win32;

/// <summary>
/// Asks the shell whether a window is on the current virtual desktop. Use on
/// the message-loop thread, never inside a WinEvent callback: the call can let
/// further events in, even one that disposes this object.
/// </summary>
internal sealed unsafe class VirtualDesktopQuery : IDisposable
{
    // ShObjIdl_core.h: IVirtualDesktopManager, first method after IUnknown.
    private static readonly Guid CLSID_VirtualDesktopManager = new("AA509086-5CA9-4C25-8F95-589D3C07B48A");
    private static readonly Guid IID_IVirtualDesktopManager = new("A5CD92FF-29BE-454C-8D04-D82879FB3F1B");
    private const int IsWindowOnCurrentVirtualDesktop = 3;
    private const uint CLSCTX_INPROC_OR_LOCAL_SERVER = 0x1 | 0x4;

    private static bool _loggedFailure;

    private IntPtr _manager;
    private bool _disposed;

    /// <summary>Null when the shell gives no answer. A destroyed window reads
    /// as true, so only false says something about the window.</summary>
    public bool? IsOnCurrentDesktop(IntPtr hwnd)
    {
        // An object from before an Explorer restart fails; a new one gets one try.
        var hr = 0;
        for (var isNew = false; !isNew && !_disposed;)
        {
            isNew = _manager == IntPtr.Zero;
            if (isNew)
            {
                hr = MfInterop.CoCreateInstance(CLSID_VirtualDesktopManager, IntPtr.Zero,
                    CLSCTX_INPROC_OR_LOCAL_SERVER, IID_IVirtualDesktopManager, out var created);
                if (hr < 0 || created == IntPtr.Zero) break;
                if (_disposed || _manager != IntPtr.Zero) Wv2.Release(created);
                else _manager = created;
                if (_disposed) break;
            }
            var manager = _manager;
            var on = 0;
            Wv2.AddRef(manager);
            try
            {
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int*, int>)
                    Wv2.Slot(manager, IsWindowOnCurrentVirtualDesktop))(manager, hwnd, &on);
            }
            finally { Wv2.Release(manager); }
            if (hr == 0) return on != 0;
            if (_manager == manager) Drop();
        }
        if (!_disposed && !_loggedFailure)
        {
            _loggedFailure = true;
            Log.Warn($"virtual-desktop query failed hr=0x{hr:X8}; further ones are not logged");
        }
        return null;
    }

    private void Drop()
    {
        var manager = _manager;
        _manager = IntPtr.Zero;
        if (manager != IntPtr.Zero) Wv2.Release(manager);
    }

    public void Dispose()
    {
        _disposed = true;
        Drop();
    }
}
