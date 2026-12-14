using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace PenAnnotationOverlay;

// Finds the display a pen tablet is mapped to, as Windows reports it for each pointer device.
internal static class PenDisplay
{
    private const uint IntegratedPen = 1, ExternalPen = 2;

    // Returns the displays that pen devices are mapped to. A device mapped to the whole virtual
    // desktop (an unmapped tablet) does not single out a display, so it is skipped.
    internal static List<Forms.Screen> MappedScreens()
    {
        var found = new List<Forms.Screen>();
        try
        {
            uint count = 0;
            if (!GetPointerDevices(ref count, null) || count == 0 || count > 256) return found;
            var devices = new PointerDeviceInfo[count];
            if (!GetPointerDevices(ref count, devices)) return found;
            for (int i = 0; i < count; i++)
            {
                if (devices[i].PointerDeviceType is not (IntegratedPen or ExternalPen)) continue;
                if (!GetPointerDeviceRects(devices[i].Device, out _, out Rect display)) continue;
                var bounds = Drawing.Rectangle.FromLTRB(display.Left, display.Top, display.Right, display.Bottom);
                foreach (Forms.Screen screen in Forms.Screen.AllScreens)
                {
                    if (screen.Bounds == bounds && !found.Exists(s => s.DeviceName == screen.DeviceName)) found.Add(screen);
                }
            }
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException or MarshalDirectiveException)
        {
            // Older Windows without pointer device queries: fall back to what the pen was last seen on.
        }
        return found;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        internal int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PointerDeviceInfo
    {
        internal uint DisplayOrientation;
        internal IntPtr Device;
        internal uint PointerDeviceType;
        internal IntPtr Monitor;
        internal uint StartingCursorId;
        internal ushort MaxActiveContacts;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 520)] internal string ProductString;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPointerDevices(ref uint count, [Out] PointerDeviceInfo[]? devices);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPointerDeviceRects(IntPtr device, out Rect pointerRect, out Rect displayRect);
}
