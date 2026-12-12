using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using Microsoft.Win32;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace PenAnnotationOverlay;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        bool background = Array.IndexOf(args, "--background") >= 0;
        using var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PenAnnotationOverlay.Show");
        using var instance = new Mutex(true, @"Local\PenAnnotationOverlay", out bool firstInstance);
        if (!firstInstance)
        {
            if (!background) showRequest.Set();
            return;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var host = new HwndSource(new HwndSourceParameters("PenAnnotationOverlay.Hotkey")
        {
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
            WindowStyle = 0
        });
        using var menu = new Forms.ContextMenuStrip();
        using var tray = new Forms.NotifyIcon
        {
            Icon = Drawing.SystemIcons.Application,
            Text = "펜 주석 · Alt+Q",
            ContextMenuStrip = menu,
            Visible = true
        };

        var displays = new Dictionary<string, OverlayWindow>(StringComparer.OrdinalIgnoreCase);
        OverlayWindow? overlay = null;
        Drawing.Rectangle activeBounds = default;
        TabletMonitor? tabletMonitor = null;
        bool changingFrame = false;

        void RefreshPenWake()
        {
            if (!changingFrame) tabletMonitor?.SetPenWake(overlay?.IsVisible != true || !overlay.IsDrawingMode);
        }

        OverlayWindow CreateOverlay(Forms.Screen display)
        {
            var window = new OverlayWindow(display.Bounds);
            window.NewFrameRequested += (_, _) => QueueToggle(true);
            window.HideRequested += (_, _) => HideOverlay();
            window.DrawingModeChanged += (_, _) => RefreshPenWake();
            window.Closed += (_, _) =>
            {
                if (displays.TryGetValue(display.DeviceName, out var saved) && ReferenceEquals(saved, window))
                    displays.Remove(display.DeviceName);
                if (!ReferenceEquals(overlay, window)) return;
                overlay = null;
                RefreshPenWake();
            };
            return window;
        }

        void OpenOnCursor(bool draw, bool reset = false)
        {
            if (changingFrame || overlay?.IsSaving == true) return;
            var display = Forms.Screen.FromPoint(Forms.Cursor.Position);
            displays.TryGetValue(display.DeviceName, out OverlayWindow? existing);

            changingFrame = true;
            OverlayWindow? previous = overlay;
            Drawing.Rectangle previousBounds = activeBounds;
            bool wasVisible = previous?.IsVisible == true;
            bool wasDrawing = previous?.IsDrawingMode == true;
            OverlayWindow? created = null;
            try
            {
                if (reset && existing?.HasUnsavedChanges == true &&
                    !Confirm("이 모니터의 주석을 PNG로 저장하지 않았습니다. 새로 시작할까요?"))
                    return;

                var window = !reset && existing is not null ? existing : created = CreateOverlay(display);
                if (wasVisible && previous is not null && !ReferenceEquals(previous, window))
                {
                    if (wasDrawing) previous.SetDrawingMode(false);
                    previous.Hide();
                }

                window.SetMonitorBounds(display.Bounds);
                if (window.IsVisible) window.SetDrawingMode(draw);
                else window.ShowInMode(draw);

                displays[display.DeviceName] = window;
                overlay = window;
                activeBounds = display.Bounds;
                if (reset) existing?.Close();
            }
            catch (Exception exception)
            {
                created?.Close();
                overlay = previous;
                activeBounds = previousBounds;
                if (wasVisible) previous?.ShowInMode(wasDrawing);
                MessageBox.Show(exception.Message, "드로우 모드를 열 수 없습니다");
            }
            finally
            {
                changingFrame = false;
                RefreshPenWake();
            }
        }

        void ShowOverlay()
        {
            if (overlay is { IsVisible: true, IsDrawingMode: true }) return;
            if (overlay?.IsVisible != true || !activeBounds.Contains(Forms.Cursor.Position))
                OpenOnCursor(draw: false);
        }

        void HideOverlay()
        {
            if (changingFrame || overlay is null || overlay.IsSaving) return;
            overlay.SetDrawingMode(false);
            overlay.Hide();
            tabletMonitor?.DelayPenWake();
            RefreshPenWake();
        }

        void Quit()
        {
            if (changingFrame || overlay?.IsSaving == true) return;
            changingFrame = true;
            try
            {
                if (displays.Values.Any(window => window.HasUnsavedChanges) &&
                    !Confirm("저장하지 않은 모니터 주석이 있습니다. 종료할까요?"))
                    return;

                app.Shutdown();
            }
            finally
            {
                changingFrame = false;
            }
        }
        bool Confirm(string question)
        {
            const string caption = "펜 주석";
            return (overlay?.IsVisible == true
                ? MessageBox.Show(overlay, question, caption, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                : MessageBox.Show(question, caption, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No))
                == MessageBoxResult.Yes;
        }

        void QueueToggle(bool newFrame) => app.Dispatcher.BeginInvoke(new Action(() =>
        {
            bool drawing = overlay is { IsVisible: true, IsDrawingMode: true };
            OpenOnCursor(draw: newFrame ? drawing || overlay is null : !drawing, reset: newFrame);
        }));

        menu.Items.Add("도구 막대 표시", null, (_, _) => ShowOverlay());
        menu.Items.Add("드로우 모드 전환", null, (_, _) => QueueToggle(false));
        menu.Items.Add("드로우 모드 새로 시작", null, (_, _) => QueueToggle(true));
        const string startupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string startupName = "PenAnnotationOverlay";
        var startOnLogin = new Forms.ToolStripMenuItem("Windows 로그인 시 시작");
        menu.Opening += (_, _) =>
        {
            try
            {
                using RegistryKey? entries = Registry.CurrentUser.OpenSubKey(startupKey);
                startOnLogin.Checked = entries?.GetValue(startupName) is string;
                startOnLogin.Enabled = true;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException)
            {
                startOnLogin.Enabled = false;
            }
        };
        startOnLogin.Click += (_, _) =>
        {
            try
            {
                using RegistryKey entries = Registry.CurrentUser.CreateSubKey(startupKey);
                if (entries.GetValue(startupName) is string)
                {
                    entries.DeleteValue(startupName, throwOnMissingValue: false);
                    startOnLogin.Checked = false;
                    return;
                }

                string executable = Environment.ProcessPath ?? "";
                if (!string.Equals(Path.GetFileName(executable), "PenAnnotationOverlay.exe", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("시작 메뉴에서 펜 주석을 열고 다시 설정하세요.");
                entries.SetValue(startupName, $"\"{executable}\" --background", RegistryValueKind.String);
                startOnLogin.Checked = true;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException)
            {
                MessageBox.Show(error.Message, "시작 설정을 변경할 수 없습니다");
            }
        };
        menu.Items.Add(startOnLogin);
        menu.Items.Add("종료", null, (_, _) => Quit());
        tray.DoubleClick += (_, _) => QueueToggle(false);
        host.AddHook((IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (message != 0x0312) return IntPtr.Zero;
            int id = wParam.ToInt32();
            if (id == 1)
            {
                handled = true;
                QueueToggle(false);
            }
            return IntPtr.Zero;
        });
        bool toggleRegistered = Native.RegisterHotKey(host.Handle, 1, 0x4001, 0x51);
        if (!toggleRegistered) tray.Text = "펜 주석 · 트레이에서 전환";
        var showWait = ThreadPool.RegisterWaitForSingleObject(showRequest, (_, _) =>
        {
            _ = app.Dispatcher.BeginInvoke(new Action(ShowOverlay));
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        using var deviceMonitor = new TabletMonitor(host, ShowOverlay,
            () => overlay?.IsVisible != true || !activeBounds.Contains(Forms.Cursor.Position));
        tabletMonitor = deviceMonitor;
        _ = app.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!background) ShowOverlay();
            deviceMonitor.CheckAttached();
            RefreshPenWake();
        }));
        try
        {
            app.Run();
        }
        finally
        {
            showWait.Unregister(null);
            if (toggleRegistered) Native.UnregisterHotKey(host.Handle, 1);
            tray.Visible = false;
        }
    }
}
