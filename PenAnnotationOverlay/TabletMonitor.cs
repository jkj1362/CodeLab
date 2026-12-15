using System;
using System.Runtime.InteropServices;
using System.Text;
using Forms = System.Windows.Forms;

namespace PenAnnotationOverlay;

internal sealed class TabletMonitor : Forms.NativeWindow, IDisposable
{
    private const int DeviceChange = 0x0219;
    private const int DeviceArrival = 0x8000;
    private const int DeviceRemoval = 0x8004;
    private const uint MouseDevice = 0;
    private const uint HidDevice = 2;
    private const uint WacomVendor = 0x056A;
    private const ushort WacomPage = 0xFF00;
    private const ushort WacomPenUsage = 0x0A;
    private const uint DeviceInfoCommand = 0x2000000B;
    private const uint DeviceNameCommand = 0x20000007;

    private const int StopMessage = 0x8001;
    private const int SyncCaptureMessage = 0x8002;
    private readonly Action<TabletMonitor> syncCapture;
    private readonly Action<bool> onPenInput;
    private readonly Action onArrival;
    private readonly Func<bool> shouldFollowPen;
    private readonly nint notification;
    private readonly Forms.Timer settle;
    private readonly Forms.Timer wacomCursorSettle;
    private bool penWasPresent;
    private bool wakeRegistered;
    private long rearmAt;
    private long lastMouseAt;
    // Pen reports keep arriving while the pen hovers in range. If the mouse moved the cursor at the
    // same time, the cursor position says nothing about where the pen is.
    private const int MouseQuietMilliseconds = 400;
    // Shortly after the mouse stops, tell the watcher to take the cursor position as already seen,
    // so the mouse's own movement is not mistaken for pen movement by the next pen report.
    private const int MouseSettleMilliseconds = 40;
    private readonly Action onMouseSettled;
    private readonly Forms.Timer mouseSettle;
    private nint lastMouseDevice;
    private bool lastMouseWasWacom;

    internal bool IsListening => wakeRegistered;

    internal TabletMonitor(Action<bool> onPenInput, Action onArrival, Func<bool> shouldFollowPen, Action<TabletMonitor> syncCapture, Action onMouseSettled)
    {
        this.onMouseSettled = onMouseSettled;
        mouseSettle = new Forms.Timer { Interval = MouseSettleMilliseconds };
        mouseSettle.Tick += (_, _) =>
        {
            mouseSettle.Stop();
            this.onMouseSettled();
        };
        this.onPenInput = onPenInput;
        this.onArrival = onArrival;
        this.shouldFollowPen = shouldFollowPen;
        this.syncCapture = syncCapture;
        CreateHandle(new Forms.CreateParams { Parent = new IntPtr(-3) }); // HWND_MESSAGE
        settle = new Forms.Timer { Interval = 600 };
        settle.Tick += (_, _) =>
        {
            settle.Stop();
            if (wakeRegistered) CheckAttached();
        };
        // The driver's vendor report can arrive just before its cursor update.
        wacomCursorSettle = new Forms.Timer { Interval = 24 };
        wacomCursorSettle.Tick += (_, _) =>
        {
            wacomCursorSettle.Stop();
            if (wakeRegistered && !mouseSettle.Enabled && shouldFollowPen()) onPenInput(true);
        };
        var hid = new DeviceInterface
        {
            Size = Marshal.SizeOf<DeviceInterface>(),
            Type = 5, // DBT_DEVTYP_DEVICEINTERFACE
            ClassGuid = new Guid("4d1e55b2-f16f-11cf-88cb-001111000030")
        };
        notification = RegisterDeviceNotification(Handle, ref hid, 0);
    }

    internal bool SetPenWake(bool enabled)
    {
        if (!enabled)
        {
            settle.Stop();
            wacomCursorSettle.Stop();
            mouseSettle.Stop();
        }
        if (wakeRegistered == enabled) return true;
        const uint sink = 0x00000100;
        const uint remove = 0x00000001;
        var devices = new RawRegistration[]
        {
            new() { UsagePage = 0x0D, Usage = 0x01, Flags = enabled ? sink : remove, Target = enabled ? Handle : 0 },
            new() { UsagePage = 0x0D, Usage = 0x02, Flags = enabled ? sink : remove, Target = enabled ? Handle : 0 },
            new() { UsagePage = 0x0D, Usage = 0x20, Flags = enabled ? sink : remove, Target = enabled ? Handle : 0 },
            new() { UsagePage = WacomPage, Usage = WacomPenUsage, Flags = enabled ? sink : remove, Target = enabled ? Handle : 0 },
            new() { UsagePage = 0x01, Usage = 0x02, Flags = enabled ? sink : remove, Target = enabled ? Handle : 0 }
        };
        if (!RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RawRegistration>())) return false;
        wakeRegistered = enabled;
        // Ignore the pen-up reports from tapping the toolbar's hide button.
        if (enabled) DelayPenWake();
        return true;
    }

    private void DelayPenWake() => rearmAt = Environment.TickCount64 + 600;

    internal void CheckAttached(bool showOnArrival = true)
    {
        bool present = HasPenTablet();
        bool appeared = present && !penWasPresent;
        penWasPresent = present;
        if (appeared && showOnArrival) onArrival();
    }

    internal void RequestStop() => _ = PostMessage(Handle, StopMessage, 0, 0);

    internal void RequestCaptureSync() => _ = PostMessage(Handle, SyncCaptureMessage, 0, 0);

    protected override void WndProc(ref Forms.Message message)
    {
        if (message.Msg == StopMessage)
        {
            Forms.Application.ExitThread();
            return;
        }
        if (message.Msg == SyncCaptureMessage)
        {
            syncCapture(this);
            return;
        }
        if (message.Msg == 0x00FF && wakeRegistered)
        {
            InputSource source = ReadInputSource(message.LParam);
            if (source == InputSource.Mouse)
            {
                lastMouseAt = Environment.TickCount64;
                wacomCursorSettle.Stop();
                mouseSettle.Stop();
                mouseSettle.Start();
            }
            else if (Environment.TickCount64 >= rearmAt && shouldFollowPen())
            {
                if (source == InputSource.Standard && Environment.TickCount64 - lastMouseAt > MouseQuietMilliseconds)
                    onPenInput(false);
                else if (source == InputSource.Wacom)
                    wacomCursorSettle.Start();
            }
        }
        if (wakeRegistered && message.Msg == DeviceChange && message.WParam.ToInt64() is DeviceArrival or DeviceRemoval)
        {
            lastMouseDevice = 0;
            settle.Stop();
            settle.Start();
        }
        base.WndProc(ref message);
    }

    private enum InputSource { None, Mouse, Standard, Wacom }

    private InputSource ReadInputSource(nint report)
    {
        const uint readHeader = 0x10000005;
        uint bytes = (uint)Marshal.SizeOf<RawHeader>();
        if (GetRawInputData(report, readHeader, out RawHeader header, ref bytes, bytes) == uint.MaxValue ||
            header.Device == 0) return InputSource.None;

        if (header.Type == HidDevice) return ReadDevicePenSource(header.Device);
        if (header.Type != MouseDevice) return InputSource.None;

        // Wacom can also publish mouse packets for its pen. The vendor HID report
        // drives detection; these companion packets must not cancel that wake.
        if (header.Device != lastMouseDevice)
        {
            lastMouseDevice = header.Device;
            var name = new StringBuilder(512);
            uint characters = (uint)name.Capacity;
            lastMouseWasWacom = GetRawInputDeviceName(header.Device, DeviceNameCommand, name, ref characters) != uint.MaxValue &&
                name.ToString().Contains("VID_056A", StringComparison.OrdinalIgnoreCase);
        }

        return lastMouseWasWacom ? InputSource.None : InputSource.Mouse;
    }

    private static InputSource ReadDevicePenSource(nint device)
    {
        var info = new RawHidInfo { Size = 32 };
        uint bytes = info.Size;
        if (GetRawInputDeviceInfo(device, DeviceInfoCommand, ref info, ref bytes) == uint.MaxValue)
            return InputSource.None;

        return ClassifyPenSource(info.Vendor, info.UsagePage, info.Usage);
    }

    private static InputSource ClassifyPenSource(uint vendor, ushort page, ushort usage)
    {
        // 0x01 is the generic digitizer collection some tablet drivers (XP-Pen) expose in Windows Ink mode.
        if (page == 0x0D && usage is 0x01 or 0x02 or 0x20) return InputSource.Standard;
        if (vendor == WacomVendor && page == WacomPage && usage == WacomPenUsage) return InputSource.Wacom;
        return InputSource.None;
    }

    private static bool HasPenTablet()
    {
        uint count = 0;
        uint size = (uint)Marshal.SizeOf<RawDevice>();
        if (GetRawInputDeviceList(null, ref count, size) != uint.MaxValue && count is > 0 and < 4096)
        {
            var devices = new RawDevice[count];
            uint available = GetRawInputDeviceList(devices, ref count, size);
            if (available <= devices.Length)
            {
                for (int i = 0; i < available; i++)
                {
                    if (devices[i].Type != HidDevice) continue;
                    if (ReadDevicePenSource(devices[i].Handle) != InputSource.None) return true;
                }
            }
        }

        return false;
    }

    public void Dispose()
    {
        SetPenWake(false);
        settle.Dispose();
        mouseSettle.Dispose();
        wacomCursorSettle.Dispose();
        if (notification != 0) _ = UnregisterDeviceNotification(notification);
        DestroyHandle();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInterface
    {
        internal int Size, Type, Reserved;
        internal Guid ClassGuid;
        internal ushort Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawRegistration
    {
        internal ushort UsagePage, Usage;
        internal uint Flags;
        internal nint Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawHeader
    {
        internal uint Type, Size;
        internal nint Device, WParam;
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(RawRegistration[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(nint report, uint command, out RawHeader header, ref uint bytes, uint headerSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct RawDevice
    {
        internal nint Handle;
        internal uint Type;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct RawHidInfo
    {
        [FieldOffset(0)] internal uint Size;
        [FieldOffset(8)] internal uint Vendor;
        [FieldOffset(20)] internal ushort UsagePage;
        [FieldOffset(22)] internal ushort Usage;
    }

    [DllImport("user32.dll", EntryPoint = "RegisterDeviceNotificationW")]
    private static extern nint RegisterDeviceNotification(nint recipient, ref DeviceInterface filter, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterDeviceNotification(nint registration);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputDeviceList([Out] RawDevice[]? devices, ref uint count, uint elementSize);

    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW")]
    private static extern uint GetRawInputDeviceInfo(nint device, uint command, ref RawHidInfo info, ref uint size);

    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW", CharSet = CharSet.Unicode)]
    private static extern uint GetRawInputDeviceName(nint device, uint command, StringBuilder name, ref uint size);
}
