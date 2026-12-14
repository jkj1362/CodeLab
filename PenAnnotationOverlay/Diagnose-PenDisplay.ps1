<#
.SYNOPSIS
  Shows which monitor Windows reports each pen tablet as mapped to, and how pen input arrives.
.DESCRIPTION
  Run in PowerShell on the PC to check (no admin rights needed, nothing is changed):
    .\Diagnose-PenDisplay.ps1             # monitors, pen devices and the monitor the app would use
    .\Diagnose-PenDisplay.ps1 -Listen 20  # also record input for 20 seconds: move the pen over the tablet
  Send the whole output when asking about a tablet that is not followed correctly.
#>
param([int]$Listen = 0)

Add-Type -AssemblyName System.Windows.Forms
Add-Type -ReferencedAssemblies System.Windows.Forms -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public static class PenDiag
{
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PointerInfo
    {
        public uint Orientation; public IntPtr Device; public uint Type; public IntPtr Monitor; public uint CursorId; public ushort Contacts;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 520)] public string Product;
    }
    [StructLayout(LayoutKind.Sequential)] struct RawDevice { public IntPtr Handle; public uint Type; }
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    struct HidInfo
    {
        [FieldOffset(0)] public uint Size; [FieldOffset(8)] public uint Vendor; [FieldOffset(12)] public uint Product;
        [FieldOffset(20)] public ushort Page; [FieldOffset(22)] public ushort Usage;
    }
    [StructLayout(LayoutKind.Sequential)] struct Reg { public ushort Page, Usage; public uint Flags; public IntPtr Target; }
    [StructLayout(LayoutKind.Sequential)] struct Hdr { public uint Type, Size; public IntPtr Device, WParam; }

    [DllImport("user32.dll", SetLastError = true)] static extern bool GetPointerDevices(ref uint n, [Out] PointerInfo[] d);
    [DllImport("user32.dll", SetLastError = true)] static extern bool GetPointerDeviceRects(IntPtr d, out Rect p, out Rect s);
    [DllImport("user32.dll")] static extern uint GetRawInputDeviceList([Out] RawDevice[] d, ref uint n, uint size);
    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW")] static extern uint HidQuery(IntPtr h, uint cmd, ref HidInfo i, ref uint sz);
    [DllImport("user32.dll")] static extern bool RegisterRawInputDevices(Reg[] d, uint n, uint size);
    [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr r, uint cmd, out Hdr h, ref uint sz, uint hs);

    public static string PointerDevices()
    {
        var o = new List<string>();
        uint n = 0;
        if (!GetPointerDevices(ref n, null) || n == 0) return "  (no pointer devices reported)";
        var d = new PointerInfo[n];
        GetPointerDevices(ref n, d);
        foreach (var x in d)
        {
            string kind = x.Type == 1 ? "integrated pen" : x.Type == 2 ? "external pen" : x.Type == 3 ? "touch" : x.Type == 4 ? "touchpad" : x.Type == 5 ? "mouse?" : "type " + x.Type;
            Rect p, s;
            string map = GetPointerDeviceRects(x.Device, out p, out s)
                ? "mapped to (" + s.L + "," + s.T + ")-(" + s.R + "," + s.B + ")" : "mapping unavailable";
            o.Add("  [" + kind + "] '" + x.Product + "' " + map);
        }
        return string.Join("\n", o);
    }

    public static string HidPenDevices()
    {
        var o = new List<string>();
        uint n = 0, sz = (uint)Marshal.SizeOf(typeof(RawDevice));
        GetRawInputDeviceList(null, ref n, sz);
        var d = new RawDevice[n];
        GetRawInputDeviceList(d, ref n, sz);
        foreach (var x in d)
        {
            if (x.Type != 2) continue;
            var i = new HidInfo { Size = 32 }; uint s = 32;
            HidQuery(x.Handle, 0x2000000B, ref i, ref s);
            if (i.Page == 0x0D || i.Page >= 0xFF00)
                o.Add("  vendor=" + i.Vendor.ToString("X4") + " product=" + i.Product.ToString("X4") + " usagePage=0x" + i.Page.ToString("X") + " usage=0x" + i.Usage.ToString("X"));
        }
        return o.Count == 0 ? "  (none)" : string.Join("\n", o);
    }

    sealed class Sink : NativeWindow
    {
        public Dictionary<string, int> Counts = new Dictionary<string, int>();
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x00FF)
            {
                uint sz = (uint)Marshal.SizeOf(typeof(Hdr)); Hdr h;
                if (GetRawInputData(m.LParam, 0x10000005, out h, ref sz, sz) != uint.MaxValue)
                {
                    string k = h.Type == 0 ? "mouse" : "hid";
                    if (h.Type == 2 && h.Device != IntPtr.Zero)
                    {
                        var i = new HidInfo { Size = 32 }; uint s = 32;
                        HidQuery(h.Device, 0x2000000B, ref i, ref s);
                        k = "hid vendor=" + i.Vendor.ToString("X4") + " usagePage=0x" + i.Page.ToString("X") + " usage=0x" + i.Usage.ToString("X");
                    }
                    int c; Counts.TryGetValue(k, out c); Counts[k] = c + 1;
                }
            }
            base.WndProc(ref m);
        }
    }

    public static string Listen(int seconds)
    {
        var w = new Sink(); w.CreateHandle(new CreateParams());
        var regs = new List<Reg>();
        foreach (ushort u in new ushort[] { 1, 2, 4, 5, 0x20 }) regs.Add(new Reg { Page = 0x0D, Usage = u, Flags = 0x100, Target = w.Handle });
        regs.Add(new Reg { Page = 0xFF00, Usage = 0x0A, Flags = 0x100, Target = w.Handle });
        regs.Add(new Reg { Page = 1, Usage = 2, Flags = 0x100, Target = w.Handle });
        RegisterRawInputDevices(regs.ToArray(), (uint)regs.Count, (uint)Marshal.SizeOf(typeof(Reg)));
        var t = new Timer { Interval = seconds * 1000 };
        t.Tick += (a, b) => { t.Stop(); Application.ExitThread(); };
        t.Start();
        Application.Run();
        var o = new List<string>();
        foreach (var kv in w.Counts) o.Add("  " + kv.Key + ": " + kv.Value + " reports");
        return o.Count == 0 ? "  (no input received)" : string.Join("\n", o);
    }
}
'@

Write-Host "== Monitors ==" -ForegroundColor Cyan
foreach ($s in [System.Windows.Forms.Screen]::AllScreens) {
    "  {0}{1}  {2}x{3} at ({4},{5})" -f $s.DeviceName, $(if ($s.Primary) { ' (primary)' } else { '' }), $s.Bounds.Width, $s.Bounds.Height, $s.Bounds.X, $s.Bounds.Y
}

Write-Host "`n== Pointer devices as Windows reports them ==" -ForegroundColor Cyan
[PenDiag]::PointerDevices()

Write-Host "`n== Verdict (what Pen Annotation Overlay uses to place the drawing surface) ==" -ForegroundColor Cyan
$text = [PenDiag]::PointerDevices()
$hit = @()
foreach ($s in [System.Windows.Forms.Screen]::AllScreens) {
    $b = $s.Bounds
    if ($text -match [regex]::Escape("pen] '") -and $text -match [regex]::Escape("mapped to ($($b.X),$($b.Y))-($($b.X + $b.Width),$($b.Y + $b.Height))")) { $hit += $s.DeviceName }
}
if ($hit.Count -gt 0) { "  Windows reports the pen as mapped to: $($hit -join ', '). The app uses this only until it has seen the pen move; after that it uses the monitor the pen was actually on. Some drivers keep a default here that ignores their own monitor setting." }
else { "  No pen is mapped to a single monitor in Windows. The app falls back to the monitor the pen was last seen on, then the cursor's monitor." }

Write-Host "`n== HID pen/vendor devices ==" -ForegroundColor Cyan
[PenDiag]::HidPenDevices()

if ($Listen -gt 0) {
    Write-Host "`n== Recording input for $Listen seconds: move the pen over the tablet now ==" -ForegroundColor Cyan
    [PenDiag]::Listen($Listen)
}
