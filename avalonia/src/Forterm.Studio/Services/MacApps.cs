using System.Runtime.InteropServices;

namespace Forterm.Studio.Services;

/// <summary>macOS: whether LaunchServices knows an application by its bundle identifier, wherever it is installed, without
/// starting it (alpha.29: Windows App for the remote desktop trial).</summary>
static class MacApps
{
    /// <summary>Windows App, as Microsoft Remote Desktop for Mac was before (the same identifier; it takes rdp:// and .rdp).</summary>
    public const string WindowsApp = "com.microsoft.rdc.macos";

    const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const string Services = "/System/Library/Frameworks/CoreServices.framework/CoreServices";
    const uint Utf8 = 0x08000100; // kCFStringEncodingUTF8

    [DllImport(Foundation)] static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, uint encoding);
    [DllImport(Foundation)] static extern nint CFArrayGetCount(IntPtr array);
    [DllImport(Foundation)] static extern void CFRelease(IntPtr value);
    [DllImport(Services)] static extern IntPtr LSCopyApplicationURLsForBundleIdentifier(IntPtr bundleIdentifier, IntPtr error);

    public static bool Has(string bundleIdentifier)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        IntPtr id = CFStringCreateWithCString(IntPtr.Zero, bundleIdentifier, Utf8);
        if (id == IntPtr.Zero) return false;
        try
        {
            IntPtr found = LSCopyApplicationURLsForBundleIdentifier(id, IntPtr.Zero);
            if (found == IntPtr.Zero) return false;
            try { return CFArrayGetCount(found) > 0; }
            finally { CFRelease(found); }
        }
        finally { CFRelease(id); }
    }
}
